# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Helper library of the MCP plugin. Runs inside Visual Components (Python 3).
# Each function takes a dict of arguments and returns a JSON-serializable result.
# The plugin calls them via PythonRunner.Call(name, args).
import vcCore as vc
import vcBehaviors as vb
import math
import re as _re


def _app():
    return vc.getApplication()


def _world():
    try:
        return _app().WorldManager.ActiveWorld
    except RuntimeError:
        # inside a component script only its own world may be used
        return vc.getWorld()


def _sim_update():
    """Brings joint values and world matrices up to date (VC updates them only when it renders; after a script moved a
    node or set a PositionMatrix they can be stale)."""
    try:
        vc.getSimulation().update()
    except Exception:
        pass


def sim_update(a):
    _sim_update()
    return {}


def _comp(name):
    if not name:
        raise ValueError("Component name is missing.")
    c = _world().findComponent(name)
    if c is None:
        for x in _world().Components:
            if x.Name.lower() == name.lower():
                return x
        raise ValueError("Component not found: " + name)
    return c


def _r(v):
    return round(float(v), 4)


def _pose(m):
    p = m.P
    w = m.WPR
    return {"x": _r(p.X), "y": _r(p.Y), "z": _r(p.Z), "rx": _r(w.X), "ry": _r(w.Y), "rz": _r(w.Z)}


def _matrix(a, base=None):
    """Builds a matrix from x,y,z (mm) and rx,ry,rz (degrees). Missing values are taken from 'base'."""
    m = vc.vcMatrix.new()
    b = _pose(base) if base is not None else {"x": 0, "y": 0, "z": 0, "rx": 0, "ry": 0, "rz": 0}
    v = {k: float(a[k]) if a.get(k) is not None else b[k] for k in b}
    m.translateAbs(v["x"], v["y"], v["z"])
    m.rotateRelZ(v["rz"])
    m.rotateRelY(v["ry"])
    m.rotateRelX(v["rx"])
    return m


def _interfaces(c):
    """Interfaces of a component on all of its nodes (links of a robot too), not only on the root node.
    Attached components (other components below a node) are not included."""
    out = []

    def walk(node, depth):
        for b in node.Behaviors:
            if isinstance(b, (vb.vcSimInterface, vb.vcOneToManyInterface)):
                out.append(b)
        if depth > 12:
            return
        for ch in node.Children:
            owner = getattr(ch, "Component", None)
            if owner is not None and owner.Name != c.Name:
                continue
            walk(ch, depth + 1)
    try:
        walk(c, 0)
    except Exception:
        out = [b for b in c.getBehaviors() if isinstance(b, (vb.vcSimInterface, vb.vcOneToManyInterface))]
    return out


# ---------------------------------------------------------------- Interfaces and signals

def interfaces(a):
    c = _comp(a.get("component"))
    out = []
    for i in _interfaces(c):
        connected = []
        try:
            if isinstance(i, vb.vcOneToManyInterface):
                connected = [x.Name for x in i.ConnectedComponents]
            elif i.ConnectedComponent is not None:
                connected = [i.ConnectedComponent.Name]
        except Exception:
            pass
        sections = []
        for s in i.Sections:
            sec = {"name": s.Name, "fields": [f.Name for f in s.Fields], "frame": s.Frame.Name if s.Frame is not None else None}
            try:
                m = _frame_world(s)
            except Exception:
                m = None
            if m is not None:
                # where the port is and which way its frame points (X axis), in world coordinates
                sec["world"] = {"x": _r(m.P.X), "y": _r(m.P.Y), "z": _r(m.P.Z), "rz": _r(m.WPR.Z),
                                "x_axis": [_r(m.N.X), _r(m.N.Y), _r(m.N.Z)]}
            sections.append(sec)
        out.append({
            "name": i.Name,
            "kind": "one-to-many" if isinstance(i, vb.vcOneToManyInterface) else "one-to-one",
            "sections": sections,
            "connected_to": connected,
        })
    signals = []
    for b in c.getBehaviors():
        if isinstance(b, vb.vcSignal):
            signals.append({"name": b.Name, "type": str(b.Type).split(".")[-1],
                            "connections": [(s.Component.Name + "." + s.Name) for s in b.Connections]})
    m = c.WorldPositionMatrix
    return {"component": c.Name, "origin_world": {"x": _r(m.P.X), "y": _r(m.P.Y), "z": _r(m.P.Z), "rz": _r(m.WPR.Z)},
            "interfaces": out, "signals": signals,
            "note": "sections[].world: position of the port frame and its X axis in world coordinates (mm)."}


def _frame_world(section):
    f = section.Frame
    if f is None:
        return None
    return section.Interface.Node.WorldPositionMatrix * f.NodePositionMatrix


def _away_from(ca, cb, m):
    """Horizontal distance between component_a's box centre and component_b's box centre when component_b had matrix m."""
    try:
        ba = _box_world(ca.WorldPositionMatrix, ca.BoundingBox)
        c = cb.BoundingBox.Center
        p = m * vc.vcVector.new(c.X, c.Y, c.Z)
        if ba is None:
            q = ca.WorldPositionMatrix.P
            ax, ay = q.X, q.Y
        else:
            ax, ay = (ba[0][0] + ba[1][0]) / 2.0, (ba[0][1] + ba[1][1]) / 2.0
        return ((p.X - ax) ** 2 + (p.Y - ay) ** 2) ** 0.5
    except Exception:
        return 0.0


def _conveyor_overlaps(cb, tol=30.0):
    """Components whose boxes reach more than tol mm into conveyor cb in every axis (a conveyor docked over its neighbour)."""
    try:
        if not _is_conveyor(cb):
            return []
        mine = _box_world(cb.WorldPositionMatrix, cb.BoundingBox)
        if mine is None:
            return []
        own = set(_carrier_chain(cb))
        out = []
        for o in _world().Components:
            if o.Name == cb.Name or o.Name in own or cb.Name in _carrier_chain(o):
                continue
            b = _box_world(o.WorldPositionMatrix, o.BoundingBox)
            if b is None:
                continue
            depth = min(min(mine[1][k], b[1][k]) - max(mine[0][k], b[0][k]) for k in range(3))
            if depth > tol:
                out.append("%s (%d mm)" % (o.Name, int(round(depth))))
        return out
    except Exception:
        return []


def _process_from_container(res, ca, cb, ia, ib):
    """A process docked with its input at a conveyor end takes the products physically: its TransportIn must take them
    'From Container'. With 'From Previous Process' (default of some processes) it takes one product and then waits.
    One process: set; several processes: warn (which one takes the conveyor parts is the user's decision)."""
    try:
        def executor(c):
            return next((b for b in c.Behaviors if "PROCESS_EXECUTOR" in str(b.Type)), None)
        for conv, proc, pi in ((ca, cb, ib), (cb, ca, ia)):
            # an inline process has a path too: a conveyor here is a component with a path and without processes
            if not _is_conveyor(conv) or executor(conv) is not None:
                continue
            inp = _flow_interface(proc, False)
            if inp is None or inp.Name != pi.Name:
                continue
            ex = executor(proc)
            if ex is None:
                continue
            waiting = []
            for p in ex.Processes:
                tin = next((s for s in p.Statements if "TransportIn" in type(s).__name__), None)
                if tin is not None and _prop_value(tin, "Source") == "From Previous Process":
                    waiting.append((p, tin))
            if not waiting:
                return
            if len(list(ex.Processes)) == 1:
                p, tin = waiting[0]
                _find_prop(tin, "Source").Value = "From Container"
                res["process_source"] = ("%s.%s: TransportIn Source set from 'From Previous Process' to 'From Container', so that "
                                         "it takes the products %s brings." % (proc.Name, p.Name, conv.Name))
            else:
                _add_warning(res, "%s is docked at conveyor %s, but its process(es) %s take products 'From Previous Process': "
                                  "they wait for a transport link. Set the TransportIn Source of the process that takes the "
                                  "conveyor parts to 'From Container' (vc_process_edit)." % (
                                      proc.Name, conv.Name, ", ".join(p.Name for p, t in waiting)))
            return
    except Exception:
        pass


def rename_component(a):
    """Renames a component (used by vc_add_component when VC's C# API refuses a name right after loading a model that
    brings attached components; the Python API accepts it)."""
    c = _comp(_need(a, "component"))
    c.Name = _need(a, "name")
    return {"name": c.Name}

def connect(a):
    """Connects two components via their interfaces. component_b is snapped (if snap is set) onto component_a."""
    ca = _comp(a.get("component_a"))
    cb = _comp(a.get("component_b"))
    snap = a.get("snap", True)
    na, nb = a.get("interface_a"), a.get("interface_b")

    # already connected to each other: only snap again (e.g. after moving component_a), never plug a second pair.
    # Also with interface names and with one-to-many ports (wrappers, turntables): canConnect is false for a
    # connected pair, which used to end in "No matching interfaces"
    already = _existing_link(ca, cb, na, nb)
    if already is not None:
        if already[1] is None:
            return {"connected": True, "already_connected": True, "interface_a": ca.Name + "." + already[0].Name,
                    "interface_b": cb.Name, "moved_component_b": False,
                    "note": "%s.%s is already connected to %s; nothing changed (vc_disconnect first to connect it differently)."
                            % (ca.Name, already[0].Name, cb.Name)}
        na, nb = already[0].Name, already[1].Name
    pairs = []
    for ia in _interfaces(ca):
        if na and ia.Name != na:
            continue
        for ib in _interfaces(cb):
            if nb and ib.Name != nb:
                continue
            try:
                if ia.canConnect(ib) or ib.canConnect(ia):
                    pairs.append((ia, ib))
            except Exception:
                pass
    if not pairs and already is not None:
        pairs = [already]
    if not pairs:
        raise ValueError("No matching interfaces between '%s' and '%s'. Available: %s / %s" % (
            ca.Name, cb.Name, _iface_states(ca), _iface_states(cb)))

    # prefer free interfaces
    def free(i):
        return isinstance(i, vb.vcOneToManyInterface) or not i.IsConnected
    # material flow: prefer output of A to input of B
    def flow(p):
        return 0 if ("out" in p[0].Name.lower() and "in" in p[1].Name.lower()) else 1
    pairs.sort(key=lambda p: (0 if (free(p[0]) and free(p[1])) else 1, flow(p)))
    if not na and not nb and len(pairs) > 1:
        # several possibilities: connect only if one of them is clearly the material flow (output -> input); never guess
        flows = [p for p in pairs if flow(p) == 0 and free(p[0]) and free(p[1])]
        if len(flows) != 1:
            # otherwise accept a single pair whose names share a word (RobotInterface <-> RobotPositioner)
            import re

            def words(n):
                return set(x.lower() for x in re.findall(r"[A-Z]?[a-z]+|[A-Z]+(?![a-z])", n) if x.lower() not in ("interface", "in", "out"))
            affine = [p for p in pairs if words(p[0].Name) & words(p[1].Name) and free(p[0]) and free(p[1])]
            if len(affine) == 1:
                flows = affine
        if len(flows) != 1:
            raise ValueError("Several interface pairs can connect '%s' and '%s'; give interface_a and interface_b. Candidates: %s" % (
                ca.Name, cb.Name, ["%s.%s <-> %s.%s" % (ca.Name, x.Name, cb.Name, y.Name) for x, y in pairs]))
        pairs = flows + [p for p in pairs if p not in flows]
    ia, ib = pairs[0]

    before = _pose(cb.WorldPositionMatrix)
    before_m = vc.vcMatrix.new(cb.PositionMatrix)
    moved = False
    if snap and len(ia.Sections) > 0 and len(ib.Sections) > 0:
        # a port with several sections (flowIn / flowOut of a wrapper or turntable port: same point, opposite X axes)
        # gives several poses; the first section put an outfeed back over the wrapper and the infeed (seen: rz=180).
        # Take the pose that puts component_b farthest away from component_a's centre
        cands = []
        for sa in ia.Sections:
            fa = _frame_world(sa)
            if fa is None:
                continue
            for sb in ib.Sections:
                fb = _frame_world(sb)
                if fb is None:
                    # no frame on component_b's side (e.g. a robot's RobotPositioner): its origin goes onto the frame
                    # of component_a, as VC's plug and play does; otherwise a robot stays inside its pedestal
                    fb = cb.WorldPositionMatrix
                inv_wb = cb.WorldPositionMatrix
                inv_wb.invert()
                fb_local = inv_wb * fb          # frame of B in coordinates of B
                fb_local.invert()
                cands.append(fa * fb_local)
        if cands:
            best = cands[0]
            if len(cands) > 1:
                best = max(cands, key=lambda m: _away_from(ca, cb, m))
            cb.PositionMatrix = best
            cb.update()
            moved = True

    if already is not None:
        ok = True                       # kept the existing connection, only snapped again
    else:
        ok = ib.connect(ia)
        if not ok:
            ok = ia.connect(ib)
    res = {"connected": bool(ok), "already_connected": already is not None,
            "interface_a": ca.Name + "." + ia.Name, "interface_b": cb.Name + "." + ib.Name,
            "moved_component_b": moved, "component_b_pose_before": before, "component_b_pose": _pose(cb.WorldPositionMatrix),
            "other_candidates": [(x.Name, y.Name) for x, y in pairs[1:]]}
    after = res["component_b_pose"]
    if (abs(after["rx"]) > 1 or abs(after["ry"]) > 1) and any("ROBOT_CONTROLLER" in str(b.Type) for b in cb.getBehaviors()):
        res["warning"] = ("%s is tilted after snapping (rx=%g, ry=%g): probably the wrong interface pair. Check other_candidates "
                          "or give interface_a / interface_b." % (cb.Name, after["rx"], after["ry"]))
    turned = _conveyor_direction(a, ca, cb, ia, ib, res, before_m, already is not None)
    res = turned if turned is not None else res
    if ok and not a.get("_flow_retry"):
        _process_from_container(res, ca, cb, ia, ib)
    if moved and not a.get("_flow_retry"):
        hits = _conveyor_overlaps(cb)
        if hits:
            res["error"] = ("%s overlaps %s after docking: it lies over its neighbour instead of running away from it. Check "
                            "the interface pair (interface_a / interface_b, flow) and the pose with vc_layout_check." % (
                                cb.Name, ", ".join(hits)))
    return res


def _linked_names(i):
    try:
        if isinstance(i, vb.vcOneToManyInterface):
            return [x.Name for x in i.ConnectedComponents]
        return [i.ConnectedComponent.Name] if i.ConnectedComponent is not None else []
    except Exception:
        return []


def _existing_link(ca, cb, na=None, nb=None):
    """(interface of ca, interface of cb or None) when ca and cb are already connected (through the named interfaces)."""
    for ia in _interfaces(ca):
        if na and ia.Name != na:
            continue
        if cb.Name not in _linked_names(ia):
            continue
        ib = next((x for x in _interfaces(cb) if (not nb or x.Name == nb) and ca.Name in _linked_names(x)), None)
        if ib is None and nb:
            continue
        return ia, ib
    return None


def _iface_states(c):
    """Interface names, with their current partners: ['InInterface', 'ioPort1 (connected to Outfeed)']."""
    out = []
    for i in _interfaces(c):
        linked = _linked_names(i)
        out.append(i.Name + (" (connected to %s)" % ", ".join(linked) if linked else ""))
    return out


def _add_warning(res, text):
    res["warning"] = (res["warning"] + " " + text) if res.get("warning") else text


def _iface_role(i, c):
    """'input' or 'output' when i is the component's flow input or output (by name), else None (e.g. ioPort1)."""
    for out in (False, True):
        f = _flow_interface(c, out)
        if f is not None and f.Name == i.Name:
            return "output" if out else "input"
    return None


def _conveyor_direction(a, ca, cb, ia, ib, res, before_m, already):
    """A conveyor docked with its output runs towards component_a, with its input away from it. Reports the direction;
    with flow=a_to_b / b_to_a a conveyor docked the wrong way round is docked again with its other end (seen: an outfeed
    snapped with rz=180 ran back over the turntable without a message). Returns the new result after a correction."""
    try:
        if not _is_conveyor(cb):
            return None
        role = _iface_role(ib, cb)
        if role is None:
            return None
        res["flow"] = "%s -> %s" % ((ca.Name, cb.Name) if role == "input" else (cb.Name, ca.Name))
        want = (a.get("flow") or "").lower().replace("-", "_").replace(" ", "_")
        auto = False
        if want not in ("a_to_b", "b_to_a"):
            a_role = _iface_role(ia, ca)
            if a_role is None:
                # a port that is input and output (ioPort1 of a wrapper or turntable): component_a is upstream by the
                # convention of this tool, so the conveyor carries products away from it (seen: an outfeed snapped with
                # its output, rz=180, ran back into the wrapper)
                want, auto = "a_to_b", True
            else:
                if a_role == role:
                    res["flow_check"] = ("Products on %s run %s (%s is docked with its %s). If they should run the other way, call "
                                         "vc_connect again with flow=%s: it docks the other end of the conveyor." % (
                                             cb.Name, "away from " + ca.Name if role == "input" else "towards " + ca.Name, cb.Name,
                                             role, "b_to_a" if role == "input" else "a_to_b"))
                return None
        if (want == "a_to_b") == (role == "input"):
            return None
        other = _flow_interface(cb, role == "input")
        can = False
        try:
            can = other is not None and (ia.canConnect(other) or other.canConnect(ia))
        except Exception:
            pass
        if already or a.get("_flow_retry") or not can:
            _add_warning(res, "%s runs %s, not as flow=%s asks%s." % (
                cb.Name, res["flow"], want, "" if can else ": %s.%s cannot connect to the other end of %s" % (ca.Name, ia.Name, cb.Name)))
            return None
        try:
            ib.disconnect()
        except Exception:
            pass
        cb.PositionMatrix = before_m
        cb.update()
        r2 = connect(dict(a, interface_a=ia.Name, interface_b=other.Name, flow=want, _flow_retry=True))
        if auto:
            r2["corrected"] = ("%s was docked with its %s (%s) and would have carried products back into %s. %s.%s is input and "
                               "output, and component_a is the upstream component, so it was docked again with %s: products now "
                               "run %s. For an infeed into %s give flow=b_to_a." % (
                                   cb.Name, role, ib.Name, ca.Name, ca.Name, ia.Name, other.Name, r2.get("flow", want), ca.Name))
        else:
            r2["corrected"] = ("%s was docked with its %s (%s); flow=%s: docked again with %s, products now run %s." % (
                cb.Name, role, ib.Name, want, other.Name, r2.get("flow", want)))
        return r2
    except Exception:
        return None


def move_group(a):
    """Moves several components together by one delta in world coordinates (dx, dy, dz in mm, rz in degrees about the
    group's centre or a pivot). A component attached to another one of the group (e.g. a wrap inside a wrapper) moves
    with its carrier and is not moved a second time."""
    names = a.get("components") or []
    if isinstance(names, str):
        names = [names]
    if not names:
        raise ValueError("Give components: [\"A\", \"B\", ...].")
    comps = []
    for n in names:
        c = _comp(n)
        if c.Name not in [x.Name for x in comps]:
            comps.append(c)
    group = set(c.Name for c in comps)
    movers, rides = [], []
    for c in comps:
        carrier = next((x for x in _carrier_chain(c) if x in group), None)
        if carrier is not None:
            rides.append({"component": c.Name, "moves_with": carrier})
        else:
            movers.append(c)
    dx, dy, dz = (float(a.get(k) or 0.0) for k in ("dx", "dy", "dz"))
    rz = float(a.get("rz") or 0.0)
    if a.get("pivot") is not None:
        pv = a["pivot"]
        px, py = (float(pv[0]), float(pv[1])) if isinstance(pv, (list, tuple)) else (float(pv.get("x", 0)), float(pv.get("y", 0)))
    else:
        px = sum(c.WorldPositionMatrix.P.X for c in movers) / len(movers)
        py = sum(c.WorldPositionMatrix.P.Y for c in movers) / len(movers)
    delta = vc.vcMatrix.new()
    delta.translateAbs(px + dx, py + dy, dz)
    delta.rotateRelZ(rz)
    delta.translateRel(-px, -py, 0.0)
    moved = []
    for c in movers:
        before = _pose(c.WorldPositionMatrix)
        world = delta * c.WorldPositionMatrix
        try:
            parent_w = vc.vcMatrix.new(c.Parent.WorldPositionMatrix)
            parent_w.invert()
            local = parent_w * world
        except Exception:
            local = world
        c.PositionMatrix = local                    # PositionMatrix is relative to the node the component hangs on
        c.update()
        moved.append({"component": c.Name, "before": before, "after": _pose(c.WorldPositionMatrix)})
    res = {"moved": moved, "delta": {"dx": dx, "dy": dy, "dz": dz, "rz": rz},
           "note": "vc_undo moves them back."}
    if rz:
        res["pivot"] = {"x": _r(px), "y": _r(py)}
    if rides:
        res["moved_with_carrier"] = rides
    return res


def disconnect(a):
    cname = a.get("component") or a.get("component_a")
    if not cname:
        raise ValueError("vc_disconnect: give 'component' (the component whose connections are removed), optionally "
                         "'interface' (only this interface) or 'other' (only the connections to this component).")
    c = _comp(cname)
    name = a.get("interface")
    other = a.get("other") or a.get("component_b")
    partner = _comp(other) if other else None
    done = []
    for i in _interfaces(c):
        if name and i.Name != name:
            continue
        try:
            if not i.IsConnected:
                continue
            if partner is None:
                if i.disconnect():
                    done.append(i.Name)
                continue
            if isinstance(i, vb.vcOneToManyInterface):
                # disconnect from the partner's side: only that one connection goes
                for j in _interfaces(partner):
                    try:
                        if j.IsConnected and not isinstance(j, vb.vcOneToManyInterface) and j.ConnectedComponent == c and j.disconnect():
                            done.append("%s (%s.%s)" % (i.Name, partner.Name, j.Name))
                    except Exception:
                        pass
            elif i.ConnectedComponent == partner and i.disconnect():
                done.append(i.Name)
        except Exception:
            pass
    res = {"component": c.Name, "disconnected": done}
    if not done:
        res["note"] = "Nothing was connected%s." % ((" to " + partner.Name) if partner else "" ) + (" (interface %s)" % name if name else "")
    return res


def _signal(component, name):
    c = _comp(component)
    b = c.findBehavior(name)
    if b is None or not isinstance(b, vb.vcSignal):
        raise ValueError("Signal not found: %s.%s. Available: %s" % (
            c.Name, name, [x.Name for x in c.getBehaviors() if isinstance(x, vb.vcSignal)]))
    return b


def connect_signals(a):
    s1 = _signal(a.get("from_component"), a.get("from_signal"))
    s2 = _signal(a.get("to_component"), a.get("to_signal"))
    if a.get("disconnect"):
        ok = s1.disconnect(s2)
        return {"disconnected": bool(ok)}
    ok = s1.connect(s2)
    return {"connected": bool(ok), "from": s1.Component.Name + "." + s1.Name, "to": s2.Component.Name + "." + s2.Name}


# ---------------------------------------------------------------- Robots

def _robot(name):
    c = _comp(name)
    ctrl = None
    ex = None
    for b in c.getBehaviors():
        t = str(b.Type)
        if ctrl is None and "ROBOT_CONTROLLER" in t:
            ctrl = b
        if ex is None and "ROBOT_EXECUTOR" in t:
            ex = b
    if ctrl is None:
        raise ValueError("'%s' is not a robot (no Robot Controller found)." % c.Name)
    return c, ctrl, ex


def _joints(ctrl):
    joints = list(ctrl.Joints)
    q = [j.CurrentValue for j in joints]
    lo, hi = _joint_limits(joints, q)
    out = []
    for i, j in enumerate(joints):
        d = {"index": i, "name": j.Name, "value": _r(q[i]), "min": _r(lo[i]), "max": _r(hi[i])}
        for key, raw in (("min_expression", j.MinValue), ("max_expression", j.MaxValue)):
            if not _is_number(raw):
                d[key] = str(raw)        # coupled limit: the value above is for the current joint values
        out.append(d)
    return out


# ---------------------------------------------------------------- Joint limits as expressions
#
# Palletizers and other parallelogram robots have coupled limits: the limit of J3 depends on J2, e.g.
# MinValue = "max(J2-65,-20)". vcJoint.MinValue then is that text, not a number; float() fails on it.

_LIMIT_FUNCS = {"min": min, "max": max, "abs": abs, "sqrt": math.sqrt, "sin": math.sin, "cos": math.cos,
                "tan": math.tan, "asin": math.asin, "acos": math.acos, "atan": math.atan, "atan2": math.atan2,
                "floor": math.floor, "ceil": math.ceil, "round": round, "pow": pow, "exp": math.exp,
                "log": math.log, "log10": math.log10, "mod": math.fmod}
_LIMIT_CODE = {}


def _is_number(v):
    if isinstance(v, (int, float)):
        return True
    try:
        float(str(v).strip())
        return True
    except ValueError:
        return False


def _limit_env(joints, q):
    """Names a limit expression may use: the joint names and J1..Jn (by position), with the values q."""
    env = dict(_LIMIT_FUNCS)
    for i, (j, v) in enumerate(zip(joints, q)):
        env["J%d" % (i + 1)] = float(v)
        try:
            env[j.Name] = float(v)
        except Exception:
            pass
    return env


def _limit_value(raw, env):
    """A joint limit: a number or a VC expression such as 'max(J2-65,-20)'. Raises ValueError for an expression
    it cannot evaluate (unknown name, VC's 'c ? a : b')."""
    if isinstance(raw, (int, float)):
        return float(raw)
    s = str(raw).strip()
    try:
        return float(s)
    except ValueError:
        pass
    code = _LIMIT_CODE.get(s)
    if code is None:
        if "?" in s or "__" in s or _re.search(r"[^A-Za-z0-9_.,+\-*/() ]", s):
            raise ValueError("joint limit expression %r is not supported" % s)
        code = _LIMIT_CODE[s] = compile(s, "<joint limit>", "eval")
    for name in code.co_names:
        if name not in env:
            raise ValueError("joint limit expression %r uses unknown name %r" % (s, name))
    return float(eval(code, {"__builtins__": {}}, env))


def _joint_limits(joints, q):
    """Lower and upper limit of every joint at the joint values q (coupled limits evaluated there). A limit that
    cannot be evaluated counts as -/+ 360 so that it never blocks a check by mistake."""
    joints = list(joints)
    env = _limit_env(joints, q)
    lo, hi = [], []
    for j in joints:
        for raw, out, dflt in ((j.MinValue, lo, -360.0), (j.MaxValue, hi, 360.0)):
            try:
                out.append(_limit_value(raw, env))
            except (ValueError, TypeError, ZeroDivisionError, OverflowError):
                out.append(dflt)
    return lo, hi


def _static_limits(joints):
    """Envelope of the limits over the whole range: a coupled limit is evaluated at the corners of the joints it
    depends on (min/max of linear terms take their extremes there). For sampling and margins, not for checks."""
    joints = list(joints)
    n = len(joints)
    lo, hi = [-360.0] * n, [360.0] * n
    for k, j in enumerate(joints):
        for raw, which in ((j.MinValue, 0), (j.MaxValue, 1)):
            if _is_number(raw):
                (lo if which == 0 else hi)[k] = float(raw)
    for _ in range(2):                       # a second pass when a coupled limit depends on another coupled one
        for k, j in enumerate(joints):
            for raw, which in ((j.MinValue, 0), (j.MaxValue, 1)):
                if _is_number(raw):
                    continue
                code = _LIMIT_CODE.get(str(raw).strip())
                try:
                    _limit_value(raw, _limit_env(joints, [0.0] * n))
                    code = _LIMIT_CODE.get(str(raw).strip())
                except Exception:
                    continue
                deps = [i for i, jj in enumerate(joints) if i != k and (("J%d" % (i + 1)) in code.co_names or jj.Name in code.co_names)]
                vals = []
                for mask in range(1 << len(deps)):
                    q = [0.0] * n
                    for b, i in enumerate(deps):
                        q[i] = hi[i] if mask >> b & 1 else lo[i]
                    try:
                        vals.append(_limit_value(raw, _limit_env(joints, q)))
                    except Exception:
                        pass
                if vals:
                    if which == 0:
                        lo[k] = min(vals)
                    else:
                        hi[k] = max(vals)
    return lo, hi


def _limit_violations(joints, q, tol=1e-6):
    """Joints outside their (coupled) limits at q: [{joint, value, min, max}]."""
    joints = list(joints)
    lo, hi = _joint_limits(joints, q)
    out = []
    for j, v, l, h in zip(joints, q, lo, hi):
        if v < l - tol or v > h + tol:
            out.append({"joint": j.Name, "value": _r(v), "min": _r(l), "max": _r(h)})
    return out


def _statement(s):
    d = {"index": s.Index, "type": type(s).__name__.replace("vc", "").replace("Statement", ""), "name": s.Name}
    try:
        pos = list(s.Positions)
        if pos:
            d["positions"] = [p.Name for p in pos]
    except Exception:
        pass
    for key in ("JointSpeed", "MaxSpeed", "Delay", "Routine", "Message", "Comment"):
        try:
            p = s.Properties.find(key) if hasattr(s.Properties, "find") else None
        except Exception:
            p = None
        if p is None:
            try:
                v = getattr(s, key)
            except Exception:
                continue
        else:
            v = p.Value
        if v is not None and not callable(v):
            d[key] = v if isinstance(v, (int, float, str, bool)) else getattr(v, "Name", str(v))
    return d


def robot_info(a):
    c, ctrl, ex = _robot(a.get("component"))
    info = {
        "component": c.Name,
        "joints": _joints(ctrl),
        "tool_count": len(list(ctrl.Tools)),
        "base_count": len(list(ctrl.Bases)),
        "flange_world": _pose(ctrl.FlangeNode.WorldPositionMatrix) if ctrl.FlangeNode is not None else None,
    }
    if ex is not None:
        prog = ex.Program
        routines = [prog.MainRoutine] + [r for r in prog.Routines]
        info["routines"] = [{"name": r.Name or "Main", "statements": [_statement(s) for s in r.Statements]}
                            for r in routines]
    return info


def robot_set_joints(a):
    c, ctrl, ex = _robot(a.get("component"))
    values = a.get("joints")
    if values is None:
        raise ValueError("Parameter 'joints' is missing (list of values or object {joint name: value}).")
    joints = list(ctrl.Joints)
    if isinstance(values, dict):
        for k, v in values.items():
            j = next((x for x in joints if x.Name.lower() == str(k).lower()), None)
            if j is None:
                raise ValueError("Joint not found: " + str(k))
            j.CurrentValue = float(v)
    else:
        for i, v in enumerate(values):
            if v is not None and i < len(joints):
                joints[i].CurrentValue = float(v)
    _app().render()
    return {"component": c.Name, "joints": _joints(ctrl),
            "flange_world": _pose(ctrl.FlangeNode.WorldPositionMatrix) if ctrl.FlangeNode is not None else None}


def robot_move_to(a):
    """Moves the robot immediately (without simulation) to a Cartesian target in world coordinates."""
    c, ctrl, ex = _robot(a.get("component"))
    before = [j.CurrentValue for j in ctrl.Joints]
    flange = ctrl.FlangeNode.WorldPositionMatrix
    target_world = _matrix(a, flange)
    inv = c.WorldPositionMatrix
    inv.invert()
    target = inv * target_world
    try:
        ctrl.moveImmediate(target)
    except Exception as e:
        for j, v in zip(ctrl.Joints, before):
            j.CurrentValue = v
        return {"reached": False, "error": str(e), "joints": _joints(ctrl)}
    _app().render()
    got = _pose(ctrl.FlangeNode.WorldPositionMatrix)
    want = _pose(target_world)
    err = max(abs(got[k] - want[k]) for k in ("x", "y", "z"))
    if err >= 0.5:
        # target not reachable: restore the previous position
        for j, v in zip(ctrl.Joints, before):
            j.CurrentValue = v
        _app().render()
        return {"reached": False, "position_error_mm": _r(err), "target_world": want,
                "note": "Target not reachable; the robot is back in its initial position.", "joints": _joints(ctrl)}
    return {"reached": True, "position_error_mm": _r(err), "flange_world": got, "joints": _joints(ctrl)}


def _routine(ex, name, create=False):
    prog = ex.Program
    if not name or name.lower() == "main":
        return prog.MainRoutine
    r = prog.findRoutine(name)
    if r is None:
        if not create:
            raise ValueError("Routine not found: %s. Available: %s" % (name, ["Main"] + [x.Name for x in prog.Routines]))
        r = prog.createRoutine(name)
    return r


def robot_teach(a):
    """Creates a motion statement at the current robot position in a routine."""
    import vcExecutor as vx
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("The robot has no Executor (no program possible).")
    r = _routine(ex, a.get("routine"), True)
    motion = (a.get("motion") or "joint").lower()
    t = vx.vcStatementType.LINEAR_MOTION if motion.startswith("lin") else vx.vcStatementType.JOINT_MOTION
    index = a.get("index")
    s = r.createStatement(t, int(index)) if index is not None else r.createStatement(t)
    try:
        s.readIn()
    except Exception:
        pass
    speed = a.get("speed")
    if speed is not None:
        try:
            if motion.startswith("lin"):
                s.MaxSpeed = float(speed)
            else:
                s.JointSpeed = float(speed)
        except Exception:
            pass
    name = a.get("name")
    if name:
        try:
            list(s.Positions)[0].Name = name
        except Exception:
            pass
    if a.get("tool") is not None:
        s.Tool = _frame(ctrl, "tool", a["tool"])
    if a.get("base") is not None:
        s.Base = _frame(ctrl, "base", a["base"])
    d = _statement(s)
    d["tool"] = s.Tool.Name if s.Tool is not None else None
    d["base"] = s.Base.Name if s.Base is not None else None
    return {"routine": r.Name or "Main", "statement": d, "joints": _joints(ctrl)}


def robot_edit_program(a):
    """action: add (statement without motion), delete (index), clear, create_routine, delete_routine."""
    import vcExecutor as vx
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("The robot has no Executor.")
    action = (a.get("action") or "").lower()
    if action == "create_routine":
        r = _routine(ex, a.get("routine"), True)
    elif action == "delete_routine":
        r = _routine(ex, a.get("routine"))
        if r == ex.Program.MainRoutine:
            raise ValueError("The Main routine cannot be deleted.")
        r.delete()
        return {"deleted_routine": a.get("routine")}
    elif action == "clear":
        r = _routine(ex, a.get("routine"))
        r.clear()
    elif action == "delete":
        r = _routine(ex, a.get("routine"))
        stmts = list(_scope(r, a.get("path")).Statements)
        i = int(a.get("index"))
        if i < 0 or i >= len(stmts):
            raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
        stmts[i].delete()
    elif action == "add":
        r = _routine(ex, a.get("routine"), True)
        cont = _scope(r, a.get("path"))
        t = _stype(a.get("statement"), _R_ALIASES)
        index = a.get("index")
        s = cont.createStatement(t, int(index)) if index is not None else cont.createStatement(t)
        props = dict(a.get("properties") or {})
        if isinstance(props.get("Routine"), str):
            props["Routine"] = _routine(ex, props["Routine"])
        applied, failed = _set_props(s, props, c)
        res = {"routine": r.Name or "Main", "added": _pstatement(s), "applied": applied,
               "statements": [_pstatement(x) for x in r.Statements]}
        if failed:
            res["failed_properties"] = failed
        return res
    elif action == "set":
        r = _routine(ex, a.get("routine"))
        cont = _scope(r, a.get("path"))
        stmts = list(cont.Statements)
        i = int(a.get("index"))
        if i < 0 or i >= len(stmts):
            raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
        applied, failed = _set_props(stmts[i], a.get("properties"), c)
        res = {"routine": r.Name or "Main", "applied": applied, "statements": [_pstatement(x) for x in r.Statements]}
        if failed:
            res["failed_properties"] = failed
        return res
    else:
        raise ValueError("Unknown action. Allowed:add, set, delete, clear, create_routine, delete_routine.")
    return {"routine": r.Name or "Main", "statements": [_pstatement(s) for s in r.Statements]}

# ---------------------------------------------------------------- Process Modeling

def process_overview(a):
    w = _world()
    pc = w.ProcessController
    groups = []
    for g in pc.FlowGroupManager.Groups:
        steps = []
        try:
            seq = pc.FlowTable.getSequence(g)
            if seq is not None:
                for st in seq.FlowSteps:
                    ids = []
                    for grp in st.Groups:
                        try:
                            ids.append(grp.ProcessId)
                        except Exception:
                            pass
                    steps.append({"name": st.Name, "processes": ids})
        except Exception as e:
            steps = [{"error": str(e)}]
        groups.append({"name": g.Name, "product_types": [p.Name for p in g.ProductTypes], "flow_steps": steps})
    processes = []
    for c in w.Components:
        for b in c.getBehaviors():
            if "PROCESS_EXECUTOR" in str(b.Type):
                for p in b.Processes:
                    processes.append({"component": c.Name, "process": p.Name,
                                      "statements": [type(s).__name__[2:].replace("Statement", "")
                                                     for s in p.Statements]})
    return {
        "product_types": [{"name": p.Name, "flow_group": p.FlowGroup.Name if p.FlowGroup is not None else None,
                           "component_uri": p.ComponentUri, "is_assembly": p.IsAssembly}
                          for p in pc.ProductTypeManager.ProductTypes],
        "flow_groups": groups,
        "processes": processes,
        "transport_links": [_link_desc(l) for l in pc.TransportSystem.Links],
        "transport_controllers": [{"kind": k, "name": n, "component": cp}
                                  for _, k, n, cp in _transport_controllers(pc.TransportSystem)],
    }


def create_product_type(a):
    pc = _world().ProcessController
    name = a.get("name")
    if not name:
        raise ValueError("Parameter 'name' is missing.")
    gname = a.get("flow_group") or name
    g = pc.FlowGroupManager.findGroup(gname)
    if g is None:
        g = pc.FlowGroupManager.createGroup(gname)
    pt = pc.ProductTypeManager.findProductType(name)
    created = pt is None
    if created:
        pt = pc.ProductTypeManager.createProductTypeTo(g, name, bool(a.get("assembly")))
    uri = a.get("component_uri")
    if uri:
        pt.ComponentUri = uri if "://" in uri else "file:///" + uri.replace("\\", "/")
    return {"name": pt.Name, "created": created, "flow_group": pt.FlowGroup.Name if pt.FlowGroup is not None else None,
            "component_uri": pt.ComponentUri}


# ---------------------------------------------------------------- Statistics

_STAT_FIELDS = ("State", "Utilization", "BusyPercentage", "IdlePercentage", "BlockedPercentage", "FailedPercentage",
                "PartsEntered", "PartsExited", "PartsCurrent", "PartsAverageTime", "PartsMaxCount",
                "ComponentsArrived", "ComponentsDeparted", "ComponentsCurrent")


def statistics(a):
    name = a.get("component")
    comps = [_comp(name)] if name else list(_world().Components)
    out = []
    for c in comps:
        for b in c.getBehaviors():
            if isinstance(b, vb.vcStatistics):
                d = {"component": c.Name}
                for f in _STAT_FIELDS:
                    try:
                        v = getattr(b, f)
                        d[f] = round(v, 3) if isinstance(v, float) else v
                    except Exception:
                        pass
                if name or d.get("PartsEntered") or d.get("ComponentsArrived"):
                    out.append(d)
                break
    res = {"simulation_time_s": _r(vc.getSimulation().SimTime), "statistics": out}
    path = a.get("csv_path")
    if path:
        import csv, os
        if name is None:
            # for the export all components with statistics, even without throughput
            pass
        d = os.path.dirname(os.path.abspath(path))
        if d:
            os.makedirs(d, exist_ok=True)
        with open(path, "w", newline="", encoding="utf-8-sig") as f:
            wr = csv.writer(f, delimiter=";")
            wr.writerow(["component"] + list(_STAT_FIELDS))
            for row in out:
                wr.writerow([row.get("component")] + [row.get(k, "") for k in _STAT_FIELDS])
        res["csv"] = os.path.abspath(path)
    return res


# ---------------------------------------------------------------- Recording

def record(a):
    """Starts or stops recording the simulation as a video (.avi) or animated PDF."""
    import os
    import builtins
    app = _app()
    kind = (a.get("kind") or "video").lower()
    rec = app.PdfRecorder if kind == "pdf" else app.VideoRecorder
    if (a.get("action") or "start").lower() == "stop":
        path = rec.OutputFilePath
        if rec.IsRecording:
            rec.stop()
        res = {"recording": False, "file": path}
        mp4 = getattr(builtins, "_vcmcp_rec_mp4", None) if kind == "video" else None
        if mp4:
            builtins._vcmcp_rec_mp4 = None
            res.update(_avi_to_mp4(path, mp4))
        return res
    path = a.get("path")
    if not path:
        raise ValueError("Parameter 'path' is missing.")
    path = os.path.abspath(os.path.expandvars(path))
    mp4 = None
    if kind == "video" and path.lower().endswith(".mp4"):
        mp4 = path                     # VC records AVI; converted with ffmpeg at the end
    # VC writes videos as AVI and appends ".avi" to any other name; PDFs need ".pdf"
    wanted = ".pdf" if kind == "pdf" else ".avi"
    if not path.lower().endswith(wanted):
        path = os.path.splitext(path)[0] + wanted
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    if kind == "pdf":
        rec.start(path)
    else:
        kw = {"outputFilePath": path}
        if a.get("width") and a.get("height"):
            kw["width"], kw["height"] = int(a["width"]), int(a["height"])
        if a.get("fps"):
            kw["frameRate"] = max(1, min(120, int(a["fps"])))
        rec.start(**kw)
        builtins._vcmcp_rec_mp4 = mp4
    res = {"recording": bool(rec.IsRecording), "file": path}
    if mp4:
        res["mp4"] = mp4
        if not _ffmpeg():
            res["note"] = "ffmpeg was not found (PATH or VCMCP_FFMPEG); the video stays an AVI file."
    return res


def _ffmpeg():
    import os
    import shutil
    p = os.environ.get("VCMCP_FFMPEG")
    if p and os.path.exists(p):
        return p
    return shutil.which("ffmpeg")


def _avi_to_mp4(avi, mp4):
    """Converts the recorded AVI to MP4 (H.264) with ffmpeg if available; the AVI is removed after success."""
    import os
    import subprocess
    exe = _ffmpeg()
    if not exe:
        return {"mp4": None, "note": "ffmpeg was not found (PATH or environment variable VCMCP_FFMPEG); the video stays an AVI file: " + avi}
    if not os.path.exists(avi):
        return {"mp4": None, "note": "AVI file not found: " + avi}
    try:
        r = subprocess.run([exe, "-y", "-loglevel", "error", "-i", avi, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-movflags", "+faststart", mp4],
                           capture_output=True, text=True, timeout=600, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except Exception as e:
        return {"mp4": None, "note": "ffmpeg failed: %s; the AVI is kept: %s" % (e, avi)}
    if r.returncode != 0 or not os.path.exists(mp4):
        return {"mp4": None, "note": "ffmpeg failed (%s); the AVI is kept: %s" % ((r.stderr or "").strip()[:300], avi)}
    try:
        os.remove(avi)
    except Exception:
        pass
    return {"mp4": mp4, "file": mp4, "size_kb": int(os.path.getsize(mp4) / 1024)}

# ================================================================ Layout: cloning, attaching, sublayouts

def clone(a):
    """Clones a component, optionally as a linear or circular pattern."""
    c = _comp(a.get("component"))
    count = max(1, int(a.get("count") or 1))
    dx, dy, dz = float(a.get("dx") or 0), float(a.get("dy") or 0), float(a.get("dz") or 0)
    angle = float(a.get("angle_step") or 0)
    px, py = float(a.get("pivot_x") or 0), float(a.get("pivot_y") or 0)
    base = c.WorldPositionMatrix
    out = []
    for i in range(1, count + 1):
        n = c.clone(bool(a.get("shared")))
        m = c.WorldPositionMatrix
        if angle:
            r = vc.vcMatrix.new()
            r.translateAbs(px, py, 0)
            r.rotateRelZ(angle * i)
            r.translateRel(-px, -py, 0)
            m = r * m
        if dx or dy or dz:
            t = vc.vcMatrix.new()
            t.translateAbs(dx * i, dy * i, dz * i)
            m = t * m
        n.PositionMatrix = m
        n.update()
        name = a.get("name")
        if name:
            n.Name = name if count == 1 else "%s%d" % (name, i)
        d = _pose(n.WorldPositionMatrix)
        d["name"] = n.Name
        out.append(d)
    _app().render()
    return {"source": c.Name, "clones": out}


def attach(a):
    """Attaches a component to a node of another one (or detaches it: omit parent)."""
    c = _comp(a.get("component"))
    pname = a.get("parent")
    if not pname or pname.lower() in ("world", "none"):
        keep = c.WorldPositionMatrix
        _world().attachChild(c)
        c.PositionMatrix = keep
        c.update()
        _app().render()
        return {"component": c.Name, "parent": "world", "pose": _pose(c.WorldPositionMatrix)}
    p = _comp(pname)
    node = p
    nname = a.get("node")
    if nname:
        if nname.lower() in ("flange",):
            ctrl = _robot(p.Name)[1]
            node = ctrl.FlangeNode
        else:
            node = p.findNode(nname)
            if node is None:
                def names(n, acc):
                    acc.append(n.Name)
                    for ch in n.Children:
                        if ch.Type == n.Type or not isinstance(ch, vc.vcComponent):
                            names(ch, acc)
                    return acc
                raise ValueError("Node '%s' not found in %s. Available: %s" % (nname, p.Name, names(p, [])[:40]))
    if a.get("x") is not None or a.get("rx") is not None or a.get("snap"):
        # set the position relative to the target node (snap: exactly onto the node)
        node.attachChild(c)
        c.PositionMatrix = _matrix(a)
        c.update()
    else:
        # keep the world position: otherwise attachChild takes the old matrix as the relative pose
        keep = c.WorldPositionMatrix
        node.attachChild(c)
        inv = node.WorldPositionMatrix
        inv.invert()
        c.PositionMatrix = inv * keep
        c.update()
    _app().render()
    return {"component": c.Name, "parent": p.Name, "node": node.Name, "pose_world": _pose(c.WorldPositionMatrix),
            "pose_in_parent_node": _pose(c.PositionMatrix)}


def sublayout(a):
    w = _world()
    action = (a.get("action") or "list").lower()

    def find(name, lay=None):
        for l in (lay or w).ChildLayouts if hasattr(lay or w, "ChildLayouts") else []:
            if l.Name == name:
                return l
            r = find(name, l)
            if r is not None:
                return r
        return None

    def describe(lay):
        return {"name": lay.Name, "components": [c.Name for c in lay.Children if isinstance(c, vc.vcComponent)],
                "sublayouts": [describe(l) for l in lay.ChildLayouts]}

    if action in ("create", "move"):
        name = a.get("name")
        if not name:
            raise ValueError("Parameter 'name' is missing.")
        lay = find(name)
        if lay is None:
            if action == "move" and name.lower() in ("root", "world"):
                lay = w
            else:
                lay = w.createLayout(name)
        for cn in a.get("components") or []:
            lay.attachChild(_comp(cn))
    elif action == "delete":
        lay = find(a.get("name"))
        if lay is None:
            raise ValueError("Sublayout not found: %s" % a.get("name"))
        if not a.get("delete_components"):
            w.moveChildrenFrom(lay, True)
        lay.delete()
    elif action != "list":
        raise ValueError("Unknown action. Allowed:list, create, move, delete.")
    return {"root_components": [c.Name for c in w.Children if isinstance(c, vc.vcComponent)],
            "sublayouts": [describe(l) for l in w.ChildLayouts]}


# ================================================================ Process Modeling: editing

_P_ALIASES = {
    "delay": "PROCESS_DELAY", "print": "PROCESS_PRINT", "comment": "PROCESS_COMMENT", "halt": "PROCESS_HALT",
    "if": "PROCESS_IF", "while": "PROCESS_WHILE", "switch": "PROCESS_SWITCH_CASE", "break": "PROCESS_BREAK",
    "continue": "PROCESS_CONTINUE", "set_property": "PROCESS_SET_PROPERTY", "set_state": "PROCESS_SET_STATISTICS_STATE",
    "transport_in": "TRANSPORT_IN", "transport_out": "TRANSPORT_OUT", "work": "WORK", "create": "CREATE_PRODUCT",
    "remove": "REMOVE_PRODUCT", "change_type": "CHANGE_PRODUCT_TYPE", "send_signal": "SEND_SIGNAL",
    "wait_signal": "WAIT_SIGNAL", "python": "PYTHON", "run_robot_routine": "RUN_ROBOT_ROUTINE", "move_joint": "MOVE_JOINT",
    "attach": "ATTACH_PRODUCT", "detach": "DETACH_PRODUCT", "wait_property": "WAIT_PROPERTY_CONDITION",
    "get_property": "GET_PROPERTY", "buffer": "BUFFER_PRODUCTS", "set_node_visibility": "SET_NODE_VISIBILITY",
    "set_node_material": "SET_NODE_MATERIAL", "transport_pattern_in": "TRANSPORT_PATTERN_IN", "pattern_in": "TRANSPORT_PATTERN_IN",
    "start_transport_in": "START_TRANSPORT_IN", "start_transport_out": "START_TRANSPORT_OUT", "wait_transport": "WAIT_TRANSPORT",
}
_R_ALIASES = {
    "delay": "ROBOTICS_DELAY", "comment": "ROBOTICS_COMMENT", "print": "ROBOTICS_PRINT", "call": "ROBOTICS_CALL_ROUTINE",
    "set_output": "ROBOTICS_DIGITAL_OUT", "wait_input": "ROBOTICS_DIGITAL_IN", "halt": "ROBOTICS_HALT",
    "set_tool": "ROBOTICS_SET_TOOL", "set_base": "ROBOTICS_SET_BASE", "if": "ROBOTICS_IF", "while": "ROBOTICS_WHILE",
    "switch": "ROBOTICS_SWITCH_CASE", "break": "ROBOTICS_BREAK", "continue": "ROBOTICS_CONTINUE", "return": "ROBOTICS_RETURN",
    "set_property": "ROBOTICS_SET_PROPERTY", "set_state": "ROBOTICS_SET_STATISTICS_STATE",
}


def _stype(name, aliases):
    import vcExecutor as vx
    key = (name or "").strip().lower().replace(" ", "_")
    cand = aliases.get(key) or key.upper()
    if not hasattr(vx.vcStatementType, cand):
        raise ValueError("Unknown statement '%s'. Short forms: %s. Otherwise a name from vcExecutor.vcStatementType." % (
            name, sorted(aliases)))
    return getattr(vx.vcStatementType, cand)


def _resolve(value, owner):
    """Tries to resolve a name to a VC object (product type, component, behavior, frame, routine)."""
    w = _world()
    tries = []
    try:
        tries.append(w.ProcessController.ProductTypeManager.findProductType(value))
    except Exception:
        pass
    if "." in value:
        cn, bn = value.split(".", 1)
        c = w.findComponent(cn)
        if c is not None:
            tries.append(c.findBehavior(bn))
            tries.append(c.findFeature(bn))
    if owner is not None:
        try:
            tries.append(owner.findBehavior(value))
            tries.append(owner.findFeature(value))
        except Exception:
            pass
    tries.append(w.findComponent(value))
    return [t for t in tries if t is not None]


def _set_props(s, props, owner):
    applied, failed = {}, {}
    for k, v in (props or {}).items():
        p = next((x for x in s.Properties if x.Name == k), None)
        done = False
        err = None
        targets = [("prop", p)] if p is not None else []
        targets.append(("attr", None))
        for kind, pp in targets:
            values = [v]
            if isinstance(v, str):
                values += _resolve(v, owner)
            elif isinstance(v, (int, float)) and not isinstance(v, bool):
                values.append(str(v))
            for val in values:
                try:
                    if kind == "prop":
                        pp.Value = val
                    else:
                        setattr(s, k, val)
                    done = True
                    break
                except Exception as e:
                    err = e
            if done:
                break
        if done:
            applied[k] = _short(next((x.Value for x in s.Properties if x.Name == k), v))
        else:
            failed[k] = str(err) if err else "Property does not exist"
    return applied, failed


def _short(v):
    if isinstance(v, (int, float, bool)) or v is None:
        return v
    if isinstance(v, str):
        return v if len(v) <= 200 else v[:200] + "..."
    n = getattr(v, "Name", None)
    return n if isinstance(n, str) and n else str(v)[:80]


_HIDDEN = ("UUID", "ExecutedCycleTime", "icon", "IsFilterVisible")


def _pstatement(s, deep=True):
    d = {"index": s.Index, "type": type(s).__name__[2:].replace("Statement", "")}
    props = {}
    for p in s.Properties:
        if p.Name in _HIDDEN or (p.Name == "Name" and not p.Value) or (p.Name == "IsEnabled" and p.Value):
            continue
        props[p.Name] = _short(p.Value)
    if props:
        d["properties"] = props
    if deep:
        try:
            scopes = list(s.Scopes)
        except Exception:
            scopes = []
        if scopes:
            d["scopes"] = [[_pstatement(x) for x in sc.Statements] for sc in scopes]
    return d


def _scope(routine, path):
    """path: list of [statement index, scope index] for descending into If/While blocks."""
    cont = routine
    for step in path or []:
        si, sci = (step + [0])[:2] if isinstance(step, list) else (step, 0)
        stmts = list(cont.Statements)
        if si < 0 or si >= len(stmts):
            raise ValueError("path: statement index %s out of range 0..%d" % (si, len(stmts) - 1))
        scopes = list(stmts[si].Scopes)
        if sci < 0 or sci >= len(scopes):
            raise ValueError("path: statement %s has %d blocks (scopes)." % (si, len(scopes)))
        cont = scopes[sci]
    return cont


def _executor(c):
    for b in c.getBehaviors():
        if "PROCESS_EXECUTOR" in str(b.Type):
            return b
    raise ValueError("'%s' has no Process Executor (not a process component)." % c.Name)


def process_edit(a):
    """Edit the processes of a component: list, create, delete, rename, clear, add, set, delete_statement."""
    c = _comp(a.get("component"))
    ex = _executor(c)
    action = (a.get("action") or "list").lower()
    pname = a.get("process")

    def find(required=True):
        procs = list(ex.Processes)
        if not pname and len(procs) == 1:
            return procs[0]
        p = next((x for x in procs if x.Name == pname), None)
        if p is None and required:
            raise ValueError("Process not found: %s. Available: %s" % (pname, [x.Name for x in procs]))
        return p

    extra = {}
    if action == "list":
        return {"component": c.Name, "processes": [
            {"name": p.Name, "statements": [_pstatement(s) for s in p.Statements]} for p in ex.Processes]}
    if action == "create":
        if not pname:
            raise ValueError("Parameter 'process' is missing.")
        p = find(False) or ex.createProcess(pname)
    elif action == "delete":
        find().delete()
        return {"component": c.Name, "processes": [p.Name for p in ex.Processes]}
    elif action == "rename":
        p = find()
        p.Name = a.get("new_name")
    elif action == "clear":
        p = find()
        p.clear()
    elif action == "add":
        p = find()
        cont = _scope(p, a.get("path"))
        t = _stype(a.get("statement"), _P_ALIASES)
        index = a.get("index")
        s = cont.createStatement(t, int(index)) if index is not None else cont.createStatement(t)
        applied, failed = _set_props(s, a.get("properties"), c)
        extra = {"added": _pstatement(s), "applied": applied}
        if failed:
            extra["failed_properties"] = failed
    elif action == "set":
        p = find()
        cont = _scope(p, a.get("path"))
        stmts = list(cont.Statements)
        i = int(a.get("index"))
        if i < 0 or i >= len(stmts):
            raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
        applied, failed = _set_props(stmts[i], a.get("properties"), c)
        extra = {"applied": applied}
        if failed:
            extra["failed_properties"] = failed
    elif action == "delete_statement":
        p = find()
        cont = _scope(p, a.get("path"))
        stmts = list(cont.Statements)
        i = int(a.get("index"))
        if i < 0 or i >= len(stmts):
            raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
        stmts[i].delete()
    else:
        raise ValueError("Unknown action. Allowed:list, create, delete, rename, clear, add, set, delete_statement.")
    res = {"component": c.Name, "process": p.Name, "statements": [_pstatement(s) for s in p.Statements]}
    res.update(extra)
    return res


def _flow_group(name):
    pc = _world().ProcessController
    groups = list(pc.FlowGroupManager.Groups)
    if name:
        g = pc.FlowGroupManager.findGroup(name)
        if g is None:
            raise ValueError("Flow group not found: %s. Available: %s" % (name, [x.Name for x in groups]))
        return g
    if len(groups) == 1:
        return groups[0]
    raise ValueError("Please specify flow_group. Available: %s" % [x.Name for x in groups])


def _flow_steps(pc, g):
    seq = pc.FlowTable.getSequence(g)
    if seq is None:
        return []
    return [[x.ProcessId for x in st.Groups] for st in seq.FlowSteps]


def process_flow(a):
    """Reads or sets the sequence of a flow group: list of process names (or lists for alternatives)."""
    pc = _world().ProcessController
    g = _flow_group(a.get("flow_group"))
    steps = a.get("steps")
    if steps is not None:
        known = [x.ProcessId for x in pc.ProcessManager.ProcessGroups]
        plan = []
        for st in steps:
            ids = st if isinstance(st, list) else [st]
            for pid in ids:
                if pid not in known:
                    raise ValueError("Process '%s' does not exist. Available processes: %s" % (pid, known))
            plan.append(ids)
        seq = pc.FlowTable.getSequence(g) or pc.FlowTable.createSequence(g)
        for st in list(seq.FlowSteps):
            st.delete()
        for ids in plan:
            st = seq.createStep()
            for pid in ids:
                st.insertGroup(pc.ProcessManager.findProcessGroup(pid))
    return {"flow_group": g.Name, "product_types": [p.Name for p in g.ProductTypes], "steps": _flow_steps(pc, g),
            "available_processes": [x.ProcessId for x in pc.ProcessManager.ProcessGroups]}


def _transport_controllers(ts):
    out = []
    try:
        n = len(ts.Controllers)
    except Exception:
        n = 0
    for i in range(n):
        try:
            c = ts.Controllers[i]
            comp = None
            try:
                comp = c.Component.Name if c.Component is not None else None
            except Exception:
                pass
            out.append((c, type(c).__name__[2:].replace("TransportController", ""), c.Name, comp))
        except Exception:
            pass
    return out


def _tnode(ts, name):
    c = _comp(name)
    for n in ts.Nodes:
        if n.Component == c:
            return n
    raise ValueError("'%s' has no transport node. Components with a transport node: %s" % (
        c.Name, [n.Component.Name for n in ts.Nodes]))


def _link_desc(l):
    d = {"from": l.Source.Component.Name, "to": l.Destination.Component.Name,
         "flow_group": l.SupportedGroup.Name if l.SupportedGroup is not None else None,
         "controller": getattr(l.Implementer, "Name", None)}
    try:
        comp = l.Implementer.Component
        if comp is not None:
            d["controller_component"] = comp.Name
    except Exception:
        pass
    for p in l.Properties:
        if p.Name not in ("Implementer", "Source", "Destination", "SupportedGroup"):
            d[p.Name] = _short(p.Value)
    return d


def transport_link(a):
    """Transport links between process components: list, create, delete."""
    pc = _world().ProcessController
    ts = pc.TransportSystem
    action = (a.get("action") or "list").lower()
    ctrls = _transport_controllers(ts)
    if action == "create":
        src, dst = _tnode(ts, a.get("from")), _tnode(ts, a.get("to"))
        want = (a.get("controller") or "interpolating").lower()
        ctrl = None
        for c, kind, name, comp in ctrls:
            if want in (kind.lower(), name.lower(), (comp or "").lower()) or kind.lower().startswith(want):
                ctrl = c
                break
        if ctrl is None:
            raise ValueError("Transport controller '%s' not found. Available: %s" % (
                want, [{"kind": k, "name": n, "component": cp} for _, k, n, cp in ctrls]))
        all_groups = list(pc.FlowGroupManager.Groups)
        if a.get("flow_group") == "*":
            groups = all_groups
        elif a.get("flow_group") or len(all_groups) == 1:
            groups = [_flow_group(a.get("flow_group"))]
        else:
            # default: the flow groups in whose flow steps the source process comes right before the destination process
            def procs(comp):
                out = set()
                for b in comp.Behaviors:
                    if "PROCESS_EXECUTOR" in str(b.Type):
                        out.update(p.Name for p in b.Processes)
                return out
            sp, dp = procs(src.Component), procs(dst.Component)
            groups = []
            for g in all_groups:
                steps = _flow_steps(pc, g)
                if any(set(steps[k]) & sp and set(steps[k + 1]) & dp for k in range(len(steps) - 1)):
                    groups.append(g)
            if not groups:
                raise ValueError("No flow group has a flow step of %s followed by one of %s. Set the flow steps first "
                                 "(vc_process_flow) or give flow_group (or '*' for all groups). Flow groups: %s" % (
                                     src.Component.Name, dst.Component.Name,
                                     ["%s %s" % (g.Name, _flow_steps(pc, g)) for g in all_groups]))
        made, warnings = [], []
        for g in groups:
            exists = next((l for l in ts.Links if l.Source == src and l.Destination == dst and l.SupportedGroup == g), None)
            l = exists or ts.createTransportLink(src, dst, ctrl, g)
            if a.get("transport_time") is not None:
                for p in l.Properties:
                    if p.Name == "TransportTime":
                        p.Value = float(a["transport_time"])
            props = {p.Name: p for p in l.Properties}
            if a.get("approach_motion") and "ApproachMotion" in props:
                props["ApproachMotion"].Value = str(a["approach_motion"]).upper()
            if a.get("approach_mm") is not None:
                for key in ("PickApproach", "PlaceApproach"):
                    if key in props:
                        v = props[key].Value
                        props[key].Value = vc.vcVector.new(v.X, v.Y, float(a["approach_mm"]))
            made.append(_link_desc(l))
            warn = _pnp_transfer_warning(l)
            if warn:
                warnings.append(warn)
        out = {"created": made}
        if warnings:
            out["warnings"] = warnings
        between = _conveyors_between(ts, src, dst, ctrl)
        if between:
            out.setdefault("warnings", []).append(between)
        return out
    if action == "delete":
        src, dst = _tnode(ts, a.get("from")), _tnode(ts, a.get("to"))
        n = 0
        for l in list(ts.Links):
            if l.Source == src and l.Destination == dst and (not a.get("flow_group") or l.SupportedGroup.Name == a["flow_group"]):
                l.delete()
                n += 1
        return {"deleted": n}
    if action != "list":
        raise ValueError("Unknown action. Allowed:list, create, delete.")
    return {"links": [_link_desc(l) for l in ts.Links],
            "transport_nodes": [n.Component.Name for n in ts.Nodes],
            "controllers": [{"kind": k, "name": n, "component": cp} for _, k, n, cp in ctrls]}


def product_creator(a):
    """Reads or sets what a feeder creates (product type, interval, count)."""
    c = _comp(a.get("component"))
    pc = _world().ProcessController
    fc = next((b for b in c.getBehaviors() if "PRODUCT_CREATOR" in str(b.Type)), None)
    if fc is None:
        raise ValueError("'%s' has no Product Creator (not a Process Modeling feeder)." % c.Name)
    feed = fc.Feed
    mode = str(fc.FeedMode).split(".")[-1]
    if mode == "SINGLE":
        if a.get("product_type"):
            pt = pc.ProductTypeManager.findProductType(a["product_type"])
            if pt is None:
                raise ValueError("Product type not found: %s. Available: %s" % (
                    a["product_type"], [p.Name for p in pc.ProductTypeManager.ProductTypes]))
            feed.Part = pt
        if a.get("interval") is not None:
            try:
                feed.Interval.Value = float(a["interval"])
            except (TypeError, ValueError):
                feed.Interval.Value = str(a["interval"])
        if a.get("limit") is not None:
            feed.Limit = int(a["limit"])
        return {"component": c.Name, "mode": mode, "product_type": feed.Part.Name if feed.Part is not None else None,
                "interval": _short(feed.Interval.Value), "limit": feed.Limit}
    if any(a.get(k) is not None for k in ("product_type", "interval", "limit")):
        raise ValueError("The feeder is in mode %s; this tool only sets mode SINGLE. Please use vc_run_python." % mode)
    return {"component": c.Name, "mode": mode}


# ================================================================ Robots: frames, I/O, collision detectors

def _frame(ctrl, kind, ref):
    frames = list(ctrl.Tools if kind == "tool" else ctrl.Bases)
    if isinstance(ref, int) or (isinstance(ref, str) and ref.isdigit()):
        i = int(ref)
        if i < 0 or i >= len(frames):
            raise ValueError("%s index out of range 0..%d" % (kind, len(frames) - 1))
        return frames[i]
    f = next((x for x in frames if x.Name.lower() == str(ref).lower()), None)
    if f is None:
        raise ValueError("%s '%s' not found. Available: %s ..." % (kind, ref, [x.Name for x in frames][:8]))
    return f


def robot_frames(a):
    """Read or set the tool and base frames of a robot."""
    c, ctrl, ex = _robot(a.get("component"))
    kind = (a.get("kind") or "tool").lower()
    if kind not in ("tool", "base"):
        raise ValueError("kind must be 'tool' or 'base'.")
    if a.get("frame") is not None and any(a.get(k) is not None for k in ("x", "y", "z", "rx", "ry", "rz")):
        f = _frame(ctrl, kind, a["frame"])
        f.PositionMatrix = _matrix(a, f.PositionMatrix)
        _app().render()
    frames = list(ctrl.Tools if kind == "tool" else ctrl.Bases)
    out = []
    for i, f in enumerate(frames):
        p = _pose(f.PositionMatrix)
        if a.get("frame") is not None or i < 4 or any(abs(p[k]) > 1e-6 for k in p):
            p["index"] = i
            p["name"] = f.Name
            out.append(p)
    return {"component": c.Name, "kind": kind, "count": len(frames), "frames": out,
            "note": "Shown: the first four and all with non-zero values."}


def robot_connect_io(a):
    """Connects a signal of a component to a digital input or output of the robot."""
    c, ctrl, ex = _robot(a.get("component"))
    direction = (a.get("direction") or "output").lower()
    name = "Outputs" if direction.startswith("out") else "Inputs"
    smap = c.findBehavior(name)
    if smap is None and ex is not None:
        smap = ex.DigitalOutputSignals if name == "Outputs" else ex.DigitalInputSignals
    if smap is None:
        raise ValueError("The robot has no signal map '%s'." % name)
    port = int(a.get("port"))
    if a.get("disconnect"):
        smap.disconnect(port)
        return {"robot": c.Name, "map": name, "port": port, "connected": []}
    sig = _signal(a.get("signal_component"), a.get("signal"))
    smap.setPortSignal(port, sig)
    return {"robot": c.Name, "map": name, "port": port, "signal": sig.Component.Name + "." + sig.Name,
            "connected_ports": list(smap.getAllConnectedPorts())}


def _detectors():
    return [i for i in _world().LayoutItems if isinstance(i, vc.vcCollisionDetector)]


def collision_detector(a):
    """Persistent collision detectors (saved with the layout): list, create, delete, test."""
    w = _world()
    action = (a.get("action") or "list").lower()

    def desc(d):
        def names(lst):
            out = []
            for e in lst:
                n = getattr(e, "Node", None) or getattr(e, "SimNode", None) or e
                out.append(getattr(n, "Name", str(n)))
            return out
        return {"name": d.Name, "active": bool(d.Active), "a": names(d.NodeListA), "b": names(d.NodeListB),
                "tolerance": d.Tolerance,
                "a_includes_attached": any("TREE" in str(e.Scope) for e in d.NodeListA)}

    def find():
        d = next((x for x in _detectors() if x.Name == a.get("name")), None)
        if d is None:
            raise ValueError("Detector not found: %s. Available: %s" % (a.get("name"), [x.Name for x in _detectors()]))
        return d

    if action == "create":
        d = w.createLayoutItem(vc.vcLayoutItemType.COLLISION_DETECTOR)
        if a.get("name"):
            d.Name = a["name"]

        # include_attached (default): list A takes each component with everything attached to it (gripper, tool,
        # held parts), as VC's node-tree scope does; otherwise only the component's own geometry is tested
        tree = a.get("include_attached", True) is not False

        def entries(names, with_tree):
            out = []
            for n in names:
                e = vc.vcNodeListEntry.new()
                e.Node = _comp(n)
                e.Scope = vc.vcNodeListEntryScope.TREE if with_tree else vc.vcNodeListEntryScope.COMPONENT
                e.Type = vc.vcNodeListEntryType.INCLUDE
                out.append(e)
            return out
        la = a.get("a") or []
        lb = a.get("b")
        if not la:
            raise ValueError("Parameter 'a' is missing (list of component names).")
        attached = set()
        if tree:
            for n in la:
                attached.update(x.Name for x in _attached_components(_comp(n)))
        # what a component of list a stands on (pedestal, track, controller it is plugged into) touches it all the time
        carriers = set()
        for n in la:
            p = _comp(n).Parent
            guard = 0
            while p is not None and guard < 30:
                guard += 1
                owner = getattr(p, "Component", None)
                if owner is None:
                    break
                if owner.Name != n:
                    carriers.add(owner.Name)
                p = owner.Parent if owner.Name != n else p.Parent
        if not lb:
            lb = [c.Name for c in w.Components if c.Name not in la and c.Name not in attached and c.Name not in carriers]
        d.NodeListA = entries(la, tree)
        d.NodeListB = entries(lb, False)
        if a.get("tolerance") is not None:
            d.Tolerance = float(a["tolerance"])
        d.Active = True
        return {"created": desc(d)}
    if action == "delete":
        find().delete()
    elif action == "test":
        d = find()
        recs = d.testCollisions(vc.vcCollisionTestMethod.ALL_COMPONENT_COLLISIONS)
        pairs = sorted(set("%s <-> %s" % (r.NodeA.Component.Name, r.NodeB.Component.Name) for r in recs))
        res = {"detector": d.Name, "collisions": pairs}
        if not pairs:
            try:
                old = d.Tolerance
                md = d.testMinimumDistance(float(a.get("max_range") or 100000.0))
                d.Tolerance = old
                dist = [r.Distance for r in md if r.Distance is not None]
                if dist:
                    res["minimum_distance_mm"] = _r(min(dist))
            except Exception as e:
                res["minimum_distance_error"] = str(e)
        return res
    elif action != "list":
        raise ValueError("Unknown action. Allowed:list, create, delete, test.")
    return {"detectors": [desc(d) for d in _detectors()]}

def measure(a):
    """Distance between two components: origins, minimum distance of the geometry, collision yes/no."""
    ca, cb = _comp(a.get("component_a")), _comp(a.get("component_b"))
    pa, pb = ca.WorldPositionMatrix.P, cb.WorldPositionMatrix.P
    res = {"component_a": ca.Name, "component_b": cb.Name,
           "origin_distance_mm": _r(((pa.X - pb.X) ** 2 + (pa.Y - pb.Y) ** 2 + (pa.Z - pb.Z) ** 2) ** 0.5),
           "origin_delta": {"dx": _r(pb.X - pa.X), "dy": _r(pb.Y - pa.Y), "dz": _r(pb.Z - pa.Z)}}
    d = _world().createLayoutItem(vc.vcLayoutItemType.COLLISION_DETECTOR)
    try:
        def entry(c):
            e = vc.vcNodeListEntry.new()
            e.Node = c
            e.Scope = vc.vcNodeListEntryScope.COMPONENT
            e.Type = vc.vcNodeListEntryType.INCLUDE
            return e
        d.NodeListA = [entry(ca)]
        d.NodeListB = [entry(cb)]
        recs = d.testCollisions(vc.vcCollisionTestMethod.FIRST_COLLISION)
        res["colliding"] = len(recs) > 0
        if not recs:
            md = d.testMinimumDistance(float(a.get("max_range") or 1000000.0))
            dist = [r.Distance for r in md if r.Distance is not None]
            if dist:
                res["minimum_distance_mm"] = _r(min(dist))
    finally:
        d.delete()
    return res

def bom(a):
    """Bill of materials: components grouped by BOM name."""
    rows = {}
    for c in _world().Components:
        if getattr(c, "IsDynamic", False):
            continue
        if not a.get("include_all") and not c.BOM:
            continue
        key = (c.BOMname or c.Name, c.BOMdescription or "")
        r = rows.setdefault(key, {"name": key[0], "description": key[1], "count": 0, "components": []})
        r["count"] += 1
        r["components"].append(c.Name)
    out = sorted(rows.values(), key=lambda r: r["name"])
    res = {"positions": len(out), "total": sum(r["count"] for r in out), "bom": out}
    path = a.get("csv_path")
    if path:
        import csv, os
        d = os.path.dirname(os.path.abspath(path))
        if d:
            os.makedirs(d, exist_ok=True)
        with open(path, "w", newline="", encoding="utf-8-sig") as f:
            wr = csv.writer(f, delimiter=";")
            wr.writerow(["Pos", "Name", "Description", "Count", "Components"])
            for i, r in enumerate(out, 1):
                wr.writerow([i, r["name"], r["description"], r["count"], ", ".join(r["components"])])
        res["csv"] = os.path.abspath(path)
    return res

def save_component(a):
    import os
    c = _comp(a.get("component"))
    path = a.get("path")
    if not path and a.get("my_models"):
        # the user's model folder of the eCatalog
        docs = os.path.join(os.environ.get("PUBLIC", r"C:\Users\Public"), "Documents", "Visual Components")
        versions = sorted([d for d in os.listdir(docs) if d[:1].isdigit()], reverse=True) if os.path.isdir(docs) else []
        base = os.path.join(docs, versions[0] if versions else "5.1", "My Models")
        sub = a.get("category") or ""
        path = os.path.join(base, sub, (a.get("file_name") or c.Name) + ".vcmx")
    if not path:
        raise ValueError("Parameter 'path' is missing (or give my_models=true).")
    path = os.path.abspath(os.path.expandvars(path))
    if not path.lower().endswith(".vcmx"):
        path += ".vcmx"
    os.makedirs(os.path.dirname(path), exist_ok=True)
    meta = {}
    for prop, key in (("Category", "category"), ("BOMdescription", "description"), ("BOMname", "bom_name")):
        if a.get(key):
            p = next((x for x in c.Properties if x.Name == prop), None)
            if p is not None:
                p.Value = str(a[key])
                meta[prop] = str(a[key])
    # save() requires a file URI; a plain path fails silently
    c.save("file:///" + path.replace("\\", "/"))
    if not os.path.exists(path):
        raise ValueError("The file was not written: " + path)
    res = {"component": c.Name, "file": path, "bytes": os.path.getsize(path)}
    if meta:
        res["metadata"] = meta
    if a.get("my_models"):
        res["note"] = ("Saved to My Models; the eCatalog shows it after it has indexed the folder (vc_catalog_search query='%s'). "
                       "VC renders the catalog preview from the component itself." % c.Name)
    return res


# ---------------------------------------------------------------- Shared helpers for the extended tools

def _val(v):
    """Turns a property value into something JSON can hold."""
    if v is None or isinstance(v, (bool, int, float, str)):
        return v
    if hasattr(v, "X") and hasattr(v, "Y") and hasattr(v, "Z") and not hasattr(v, "P"):
        return [_r(v.X), _r(v.Y), _r(v.Z)]
    if hasattr(v, "P") and hasattr(v, "WPR"):
        return _pose(v)
    if hasattr(v, "Name"):
        return v.Name
    try:
        return [_val(x) for x in v]
    except Exception:
        return str(v)


def _props(owner, skip=()):
    out = {}
    for p in owner.Properties:
        if p.Name in skip:
            continue
        try:
            out[p.Name] = _val(p.Value)
        except Exception:
            out[p.Name] = "?"
    return out


def _vector(v):
    vec = vc.vcVector.new()
    vec.X, vec.Y, vec.Z = float(v[0]), float(v[1]), float(v[2])
    return vec


def _ref_target(prop, v):
    """A component (or "Component/Node") named in a reference property value."""
    if v is None or v == "":
        return None
    if not isinstance(v, str):
        return v
    w = _world()
    c = w.findComponent(v)
    if c is None:
        c = next((x for x in w.Components if x.Name.lower() == v.lower()), None)
    if c is None and "/" in v:
        cn, nn = v.split("/", 1)
        owner = w.findComponent(cn)
        n = owner.findNode(nn) if owner is not None else None
        if n is not None:
            return n
    if c is None:
        raise ValueError("%s: component not found: %s" % (prop.Name, v))
    return c


def _is_reference(prop):
    return "Reference" in str(prop.Type) or "Reference" in type(prop).__name__


def _set_value(prop, value):
    """Assigns a JSON value to a property, converting lists to vectors and names to objects where needed."""
    t = str(prop.Type)
    if _is_reference(prop):
        # component references (e.g. SignalActions::ExcludeGrasping): VC only accepts the objects, not their names
        if t.endswith("LIST") or "List" in type(prop).__name__:
            vals = value if isinstance(value, (list, tuple)) else ([] if value in (None, "") else [value])
            prop.Value = [_ref_target(prop, v) for v in vals]
        else:
            prop.Value = _ref_target(prop, value)
    elif "Expression" in t or "Expression" in type(prop).__name__:
        # expressions are always text, e.g. "IN[3]" or "5"
        prop.Value = value if isinstance(value, str) else str(value)
    elif t.endswith("VECTOR") and isinstance(value, (list, tuple)):
        prop.Value = _vector(value)
    elif t.endswith("MATERIAL") and isinstance(value, str):
        m = _app().findMaterial(value)
        if m is None:
            raise ValueError("Material not found: " + value)
        prop.Value = m
    elif t.endswith("BOOL"):
        prop.Value = bool(value)
    elif t.endswith("INT") or t.endswith("REAL"):
        v = int(value) if t.endswith("INT") else float(value)
        prop.Value = v
        allowed = _allowed_values(prop)
        if allowed and _is_number(prop.Value) and abs(float(prop.Value) - v) > 1e-9:
            raise ValueError("%s was not accepted by %s (VC kept %s). Allowed values: %s" % (
                _fmt(v), prop.Name, _fmt(prop.Value), ", ".join(_fmt(x) for x in allowed[:40])))
    else:
        allowed = _allowed_values(prop) if isinstance(value, str) else []
        if allowed:
            value = _canonical_allowed(value, allowed)
        prop.Value = value
        if allowed and str(prop.Value) != value:
            # VC keeps the old value of a step property without an error when the new one is not one of its values
            raise ValueError(_not_allowed(prop, value, allowed))


def _allowed_values(p):
    """Step values of a property (StringStep, IntegerStep, ...): VC accepts only these."""
    for attr in ("AllowedValues", "StepValues"):
        try:
            vals = list(getattr(p, attr, None) or [])
        except Exception:
            vals = []
        if vals:
            return vals
    return []


def _norm_value(v):
    return "".join(ch for ch in str(v).lower() if ch.isalnum())


def _canonical_allowed(value, allowed):
    """The allowed value meant by 'value': exact, else the one that differs only in case, spaces or punctuation."""
    texts = [str(x) for x in allowed]
    if value in texts:
        return value
    hits = [x for x in texts if _norm_value(x) == _norm_value(value)]
    return hits[0] if len(hits) == 1 else value


def _not_allowed(prop, value, allowed):
    import difflib
    texts = [str(x) for x in allowed]
    close = difflib.get_close_matches(str(value), texts, 3, 0.5)
    return "%r is not an allowed value of %s (VC kept %r).%s Allowed values: %s" % (
        value, prop.Name, _val(prop.Value), (" Did you mean %s?" % ", ".join(repr(x) for x in close)) if close else "",
        ", ".join(texts[:40]) + (" ..." if len(texts) > 40 else ""))


def _need(a, key):
    v = a.get(key)
    if v is None or v == "":
        raise ValueError("Parameter '%s' is missing." % key)
    return v


# ---------------------------------------------------------------- Robot signal actions

# Action types of the robot's "Actions" container, with the signal value that triggers them.
_ACTION_TYPES = {
    "grasp": ("Grasp", True), "release": ("Release", False),
    "trace_on": ("TraceOn", True), "trace_off": ("TraceOff", False),
    "mount_tool": ("MountTool", True), "unmount_tool": ("UnmountTool", False),
    "swept_volume_on": ("SweptVolumeOn", True), "swept_volume_off": ("SweptVolumeOff", False),
}


def _action_container(c):
    ac = c.findBehavior("Actions")
    if ac is None:
        for b in c.Behaviors:
            if "ACTION_CONTAINER" in str(b.Type):
                return b
        raise ValueError("'%s' has no signal action configuration (no 'Actions' behavior)." % c.Name)
    return ac


def _action_type(name):
    key = (name or "").strip().lower().replace(" ", "_")
    for k, (n, v) in _ACTION_TYPES.items():
        if key in (k, n.lower()):
            return n, v
    raise ValueError("Unknown action type '%s'. Allowed: %s" % (name, ", ".join(_ACTION_TYPES)))


def _action_port(act):
    p = act.Properties.find("Port") if hasattr(act.Properties, "find") else None
    if p is None:
        for x in act.Properties:
            if x.Name == "Port":
                return int(x.Value)
        return None
    return int(p.Value)


def _find_prop(owner, name):
    for p in owner.Properties:
        if p.Name == name:
            return p
    return None


def robot_signal_actions(a):
    """Reads or changes the robot's signal actions (Actions Configuration): which digital output grasps, releases,
    mounts a tool, draws a trace or records a swept volume."""
    c, ctrl, ex = _robot(a.get("component"))
    ac = _action_container(c)
    action = (a.get("action") or "list").lower()

    if action == "list":
        port = a.get("port")
        groups = []
        for act in ac.Actions:
            p = _action_port(act)
            if port is not None and p != int(port):
                continue
            props = _props(act, skip=("Port", "Value"))
            if port is not None:
                groups.append({"type": act.Name, "port": p, "value": _val(_find_prop(act, "Value").Value), "properties": props})
                continue
            tool = props.get("UsingTool")
            g = groups[-1] if groups else None
            if g and g["type"] == act.Name and g["last_port"] == p - 1 and g.get("tool_pattern") == (tool is not None):
                g["last_port"] = p
                g["count"] += 1
            else:
                groups.append({"type": act.Name, "first_port": p, "last_port": p, "count": 1, "tool_pattern": tool is not None,
                               "example": props})
        for g in groups:
            g.pop("tool_pattern", None)
        settings = {p.Name.split("::", 1)[1]: _val(p.Value) for p in c.Properties
                    if p.Name.startswith("SignalActions::") and "BUTTON" not in str(p.Type)}
        return {"component": c.Name, "action_count": len(ac.Actions), "actions": groups, "settings": settings,
                "note": "Setting a digital output of the robot program (statement set_output) to the given value triggers the action: "
                        "e.g. Grasp on port 1 with value true picks the part in the tool's detection volume, Release on port 1 with value false drops it."}

    if action == "set":
        name, default_value = _action_type(_need(a, "type"))
        port = int(_need(a, "port"))
        act = next((x for x in ac.Actions if x.Name == name and _action_port(x) == port), None)
        created = act is None
        if created:
            template = next((x for x in ac.Actions if x.Name == name), None)
            act = ac.createAction(name)
            if template is not None:
                for tp in template.Properties:
                    try:
                        np = act.Properties.create(tp.Type, tp.Name)
                        if hasattr(tp, "AllowedValues"):
                            # step properties only accept values from their list
                            np.AllowedValues = list(tp.AllowedValues)
                        np.Value = tp.Value
                    except Exception:
                        pass
            for pname, ptype, pval in (("Port", vc.vcPropertyType.INT, port), ("Value", vc.vcPropertyType.BOOL, default_value)):
                if _find_prop(act, pname) is None:
                    act.Properties.create(ptype, pname)
        _find_prop(act, "Port").Value = port
        _find_prop(act, "Value").Value = bool(a["value"]) if a.get("value") is not None else default_value
        mapping = {"tool": "UsingTool", "detection_volume": "DetectionVolumeSize", "interface": "Interface",
                   "gravity_direction": "GravityDirection", "material": "Material"}
        for key, pname in mapping.items():
            if a.get(key) is None:
                continue
            p = _find_prop(act, pname)
            if p is None:
                if key == "tool":
                    p = act.Properties.create(vc.vcPropertyType.STRING, pname)
                elif key == "detection_volume":
                    p = act.Properties.create(vc.vcPropertyType.VECTOR, pname)
                else:
                    raise ValueError("Action type %s has no setting '%s'." % (name, key))
            if key == "tool":
                tool = str(a[key])
                names = [t.Name for t in ctrl.Tools]
                if tool.isdigit() and 1 <= int(tool) <= len(names):
                    tool = names[int(tool) - 1]
                if tool not in names:
                    raise ValueError("Tool frame not found: %s. Available: %s" % (tool, ", ".join(names[:20])))
                if hasattr(p, "AllowedValues") and tool not in list(p.AllowedValues):
                    p.AllowedValues = list(p.AllowedValues) + [tool]
                p.Value = tool
                if p.Value != tool:
                    raise ValueError("The tool frame could not be assigned to the action.")
            else:
                _set_value(p, a[key])
        for k, v in (a.get("properties") or {}).items():
            p = _find_prop(act, k)
            if p is None:
                raise ValueError("Action %s has no property '%s'. Available: %s" % (name, k, ", ".join(x.Name for x in act.Properties)))
            _set_value(p, v)
        res = {"component": c.Name, "created": created, "type": name, "port": port, "properties": _props(act)}
        value = _find_prop(act, "Value").Value
        others = [x.Name for x in ac.Actions if x is not act and x.Name != name and _action_port(x) == port
                  and _find_prop(x, "Value") is not None and _find_prop(x, "Value").Value == value]
        if others:
            res["warning"] = "Port %d with value %s also triggers: %s. Delete those actions if only %s should run." % (
                port, value, ", ".join(others), name)
        return res

    if action == "delete":
        port = int(_need(a, "port"))
        name = _action_type(a["type"])[0] if a.get("type") else None
        gone = [x for x in ac.Actions if _action_port(x) == port and (name is None or x.Name == name)]
        if not gone:
            raise ValueError("No signal action on port %d%s." % (port, " of type " + name if name else ""))
        names = [x.Name for x in gone]
        for x in gone:
            x.delete()
        return {"component": c.Name, "deleted": names, "port": port}

    if action in ("reset", "clear"):
        if action == "clear":
            ac.clear()
        else:
            btn = _find_prop(c, "SignalActions::SetDefaultSignalActionsConfig")
            if btn is None:
                raise ValueError("This robot has no default signal action configuration.")
            btn.Value = 1
        return {"component": c.Name, "action": action, "action_count": len(ac.Actions)}

    if action == "settings":
        values = a.get("settings") or {}
        if not values:
            raise ValueError("Parameter 'settings' is missing, e.g. {\"ReleaseToWorld\": true}.")
        changed = {}
        for k, v in values.items():
            p = _find_prop(c, k if "::" in k else "SignalActions::" + k)
            if p is None:
                raise ValueError("Unknown signal action setting: " + k)
            _set_value(p, v)
            changed[k] = _val(p.Value)
        return {"component": c.Name, "changed": changed}

    raise ValueError("Unknown action. Allowed: list, set, delete, reset, clear, settings")


# ---------------------------------------------------------------- Robot programs: export, import, copy, exchange

_PROGRAM_FORMAT = "vcmcp-robot-program/1"
_SKIP_STATEMENT_PROPS = ("UUID", "ExecutedCycleTime")


def _matrix_list(m):
    """Matrix as a flat list of 16 values (row by row), exact enough to restore positions."""
    rows = []
    for vec in (m.N, m.O, m.A, m.P):
        rows += [float(vec.X), float(vec.Y), float(vec.Z), float(getattr(vec, "W", 0.0))]
    return rows


def _matrix_from_list(v):
    m = vc.vcMatrix.new()
    n, o, a_, p = (_vector(v[0:3]), _vector(v[4:7]), _vector(v[8:11]), _vector(v[12:15]))
    m.N, m.O, m.A, m.P = n, o, a_, p
    return m


def _export_statement(s):
    d = {"type": str(s.Type).split(".")[-1], "properties": {}}
    for p in s.Properties:
        if p.Name in _SKIP_STATEMENT_PROPS:
            continue
        v = getattr(p, "Value", None)
        if p.Name in ("Base", "Tool"):
            d["properties"][p.Name] = v.Name if v is not None else None
        elif p.Name == "Routine":
            d["properties"][p.Name] = v.Name if v is not None else None
        else:
            d["properties"][p.Name] = _val(v)
    try:
        positions = list(s.Positions)
    except Exception:
        positions = []
    if positions:
        d["positions"] = [{"name": pos.Name, "matrix": _matrix_list(pos.PositionInReference),
                           "joints": [float(x) for x in pos.JointValues], "configuration": pos.Configuration}
                          for pos in positions]
    try:
        scopes = list(s.Scopes)
    except Exception:
        scopes = []
    if scopes:
        d["scopes"] = [[_export_statement(x) for x in sc.Statements] for sc in scopes]
    return d


def _export_program(ex):
    prog = ex.Program
    routines = [("Main", prog.MainRoutine)] + [(r.Name, r) for r in prog.Routines]
    return {"format": _PROGRAM_FORMAT,
            "routines": [{"name": n, "statements": [_export_statement(s) for s in r.Statements]} for n, r in routines]}


def _import_statement(cont, d, ctrl, ex, warnings, joint_count):
    import vcExecutor as vx
    t = d.get("type")
    if not hasattr(vx.vcStatementType, t or ""):
        warnings.append("Unknown statement type skipped: %s" % t)
        return
    s = cont.createStatement(getattr(vx.vcStatementType, t))
    for k, v in (d.get("properties") or {}).items():
        p = _find_prop(s, k)
        if p is None or v is None:
            continue
        try:
            if k in ("Base", "Tool"):
                p.Value = _frame(ctrl, k.lower(), v)
            elif k == "Routine":
                p.Value = _routine(ex, v, True)
            else:
                _set_value(p, v)
        except Exception as e:
            warnings.append("%s.%s: %s" % (t, k, e))
    positions = d.get("positions") or []
    if positions:
        try:
            have = list(s.Positions)
            for i, pd in enumerate(positions):
                pos = have[i] if i < len(have) else s.createPosition(pd.get("name") or "P%d" % (i + 1))
                if pd.get("name"):
                    pos.Name = pd["name"]
                joints = pd.get("joints") or []
                if t == "JOINT_MOTION" and joints:
                    if len(joints) != joint_count:
                        warnings.append("Joint motion %s: %d joint values for a robot with %d joints; "
                                        "the stored pose (matrix) is used instead." % (pos.Name, len(joints), joint_count))
                        pos.PositionInReference = _matrix_from_list(pd["matrix"])
                    else:
                        pos.setJoints(joints)
                else:
                    pos.PositionInReference = _matrix_from_list(pd["matrix"])
                    if pd.get("configuration"):
                        try:
                            pos.Configuration = pd["configuration"]
                        except Exception:
                            pass
        except Exception as e:
            warnings.append("%s positions: %s" % (t, e))
    scopes = d.get("scopes") or []
    if scopes:
        have = list(s.Scopes)
        for i, stmts in enumerate(scopes):
            if i >= len(have):
                warnings.append("%s: block %d does not exist on the target and was skipped." % (t, i))
                continue
            for sd in stmts:
                _import_statement(have[i], sd, ctrl, ex, warnings, joint_count)


def _import_program(ex, ctrl, data, replace=True):
    if not isinstance(data, dict) or data.get("format") != _PROGRAM_FORMAT:
        raise ValueError("Not a program exported by vc_robot_program (expected format '%s')." % _PROGRAM_FORMAT)
    prog = ex.Program
    if replace:
        prog.MainRoutine.clear()
        for r in list(prog.Routines):
            r.delete()
    warnings = []
    joint_count = len(list(ctrl.Joints))
    # create all routines first so that Call statements can refer to them
    for rd in data.get("routines") or []:
        _routine(ex, rd.get("name"), True)
    count = 0
    for rd in data.get("routines") or []:
        r = _routine(ex, rd.get("name"), True)
        for sd in rd.get("statements") or []:
            _import_statement(r, sd, ctrl, ex, warnings, joint_count)
            count += 1
    return count, warnings


def _program_summary(ex):
    prog = ex.Program
    routines = [prog.MainRoutine] + list(prog.Routines)
    return [{"name": r.Name or "Main", "statements": len(list(r.Statements))} for r in routines]


def program_snapshot(a):
    """Programs of the given robots as data (for undo of tools that change robot programs)."""
    out = {}
    for name in a.get("components") or []:
        try:
            c, ctrl, ex = _robot(name)
        except Exception:
            continue
        if ex is not None:
            out[c.Name] = _export_program(ex)
    return out


def program_restore(a):
    """Replaces the programs of robots with snapshots from program_snapshot (undo / redo)."""
    done = []
    for name, data in (a.get("programs") or {}).items():
        c, ctrl, ex = _robot(name)
        if ex is not None:
            _import_program(ex, ctrl, data, True)
            done.append(c.Name)
    try:
        _world().LayoutModified = True
        _app().render()
    except Exception:
        pass
    return {"restored": done}


def robot_program(a):
    """Exports, imports or copies the program of a robot (classic Robot Executor)."""
    import json, os
    action = (a.get("action") or "").lower()
    if action == "export":
        c, ctrl, ex = _robot(a.get("component"))
        if ex is None:
            raise ValueError("'%s' has no Executor." % c.Name)
        data = _export_program(ex)
        data["robot"] = c.Name
        data["joint_count"] = len(list(ctrl.Joints))
        path = a.get("path")
        res = {"component": c.Name, "routines": _program_summary(ex)}
        if path:
            path = os.path.abspath(os.path.expandvars(path))
            os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
            with open(path, "w", encoding="utf-8") as f:
                json.dump(data, f, indent=1)
            res["file"] = path
        else:
            res["program"] = data
        return res
    if action == "import":
        c, ctrl, ex = _robot(a.get("component"))
        if ex is None:
            raise ValueError("'%s' has no Executor." % c.Name)
        data = a.get("program")
        if data is None:
            path = os.path.abspath(os.path.expandvars(_need(a, "path")))
            if not os.path.exists(path):
                raise ValueError("File not found: " + path)
            with open(path, encoding="utf-8") as f:
                data = json.load(f)
        count, warnings = _import_program(ex, ctrl, data, a.get("replace", True))
        res = {"component": c.Name, "imported_statements": count, "routines": _program_summary(ex)}
        if warnings:
            res["warnings"] = warnings
        return res
    if action == "copy":
        src, sctrl, sex = _robot(_need(a, "from"))
        dst, dctrl, dex = _robot(_need(a, "to"))
        if sex is None or dex is None:
            raise ValueError("Both robots need an Executor.")
        count, warnings = _import_program(dex, dctrl, _export_program(sex), a.get("replace", True))
        res = {"from": src.Name, "to": dst.Name, "copied_statements": count, "routines": _program_summary(dex)}
        if warnings:
            res["warnings"] = warnings
        return res
    raise ValueError("Unknown action. Allowed: export, import, copy")


def robot_exchange(a):
    """Exchanges two robots that are both in the layout: swaps their positions, their programs and the tools mounted
    on their flange. Signal connections stay with the robot component and are not swapped."""
    ca, ctrla, exa = _robot(_need(a, "robot_a"))
    cb, ctrlb, exb = _robot(_need(a, "robot_b"))
    if ca == cb:
        raise ValueError("robot_a and robot_b are the same component.")
    ja, jb = len(list(ctrla.Joints)), len(list(ctrlb.Joints))
    warnings = []
    if ja != jb:
        warnings.append("The robots have %d and %d joints: joint motions are converted from their stored poses." % (ja, jb))
    # programs
    pa = _export_program(exa) if exa is not None and a.get("programs", True) else None
    pb = _export_program(exb) if exb is not None and a.get("programs", True) else None
    # mounted tools: components attached to the flange
    def mounted(ctrl):
        fl = ctrl.FlangeNode
        return list(fl.Children) if fl is not None else []
    ta = [x for x in mounted(ctrla) if isinstance(x, vc.vcComponent)] if a.get("tools", True) else []
    tb = [x for x in mounted(ctrlb) if isinstance(x, vc.vcComponent)] if a.get("tools", True) else []

    def unplug(tools, robot):
        """Disconnects the tools from the robot's interfaces; returns (tool, robot interface, tool interface) to replug."""
        plugs = []
        for t in tools:
            found = None
            # the mounting interface has a frame; generated signal links ("Conn_...") have none and are rebuilt by the tool
            cands = [it for it in _interfaces(t) if not isinstance(it, vb.vcOneToManyInterface)]
            cands.sort(key=lambda it: 0 if any(s.Frame is not None for s in it.Sections) else 1)
            for it in cands:
                try:
                    other = it.ConnectedComponent
                except Exception:
                    other = None
                if other == robot:
                    found = (t, None, it.Name)
                    it.disconnect()
                    break
            plugs.append(found or (t, None, None))
        return plugs
    plugs_a, plugs_b = unplug(ta, ca), unplug(tb, cb)
    # swap the world positions; each robot keeps its parent node
    ma, mb = vc.vcMatrix.new(ca.WorldPositionMatrix), vc.vcMatrix.new(cb.WorldPositionMatrix)
    def place(c, world_m):
        par = c.Parent
        if par is not None and hasattr(par, "WorldPositionMatrix"):
            inv = vc.vcMatrix.new(par.WorldPositionMatrix)
            inv.invert()
            c.PositionMatrix = inv * world_m
        else:
            c.PositionMatrix = world_m
        c.update()
    place(ca, mb)
    place(cb, ma)
    # tools follow the station: the tools of A are plugged onto B and vice versa
    def mount(plugs, robot, ctrl):
        for t, ir, it in plugs:
            try:
                connect({"component_a": robot.Name, "component_b": t.Name, "interface_a": ir, "interface_b": it})
                continue
            except Exception as e:
                warnings.append("%s could not be plugged onto %s (%s); it was attached to the flange instead." % (t.Name, robot.Name, e))
            fl = ctrl.FlangeNode
            fl.attachChild(t)
            t.PositionMatrix = vc.vcMatrix.new()
            t.update()
    mount(plugs_a, cb, ctrlb)
    mount(plugs_b, ca, ctrla)
    copied = {}
    if pa is not None and exb is not None:
        n, w = _import_program(exb, ctrlb, pa, True)
        copied[cb.Name] = n
        warnings += ["%s: %s" % (cb.Name, x) for x in w]
    if pb is not None and exa is not None:
        n, w = _import_program(exa, ctrla, pb, True)
        copied[ca.Name] = n
        warnings += ["%s: %s" % (ca.Name, x) for x in w]
    _app().render()
    res = {"robot_a": {"name": ca.Name, "now_at": _pose(ca.WorldPositionMatrix), "tools": [t.Name for t in tb]},
           "robot_b": {"name": cb.Name, "now_at": _pose(cb.WorldPositionMatrix), "tools": [t.Name for t in ta]},
           "statements_copied": copied,
           "note": "Positions are copied as poses in their base frames; check reachability with vc_simulation_run. "
                   "Signal connections and signal actions stay with each robot."}
    if warnings:
        res["warnings"] = warnings
    return res


# ---------------------------------------------------------------- Saved views and layers

_SHADING = ("SMOOTH", "FLAT", "WIREFRAME", "HIDDEN_LINE", "POINTS")


def _view_info(v):
    # NOTE: never read vcView.Flags: in VC 5.1 reading it crashes the application.
    p = v.CameraMatrix.P
    return {"name": v.Name, "eye": [_r(p.X), _r(p.Y), _r(p.Z)], "orthographic": bool(v.CameraIsOrthographic),
            "fov": _r(v.CameraFovy), "shading": str(v.RenderShadingMode).split(".")[-1],
            "edges": str(v.EdgeShadingMode).split(".")[-1]}


def views(a):
    """Saved camera views of the layout: list, save (the current camera), use (fly to a view), delete."""
    w = _world()
    action = (a.get("action") or "list").lower()
    if action == "list":
        res = {"views": [_view_info(v) for v in w.Views]}
        anim = next((i for i in w.LayoutItems if type(i).__name__ == "vcViewAnimation"), None)
        if anim is not None:
            res["camera_animation"] = [{"view": _find_prop(s, "View").Value,
                                        "delay_s": _find_prop(s, "Delay").Value, "smooth": _find_prop(s, "Smooth").Value}
                                       for s in anim.Program.MainRoutine.Statements]
            res["camera_animation_enabled"] = bool(_find_prop(anim, "IsEnabled").Value)
        return res
    if action in ("animation_on", "animation_off"):
        res = view_animation_enabled({"enabled": action == "animation_on"})
        w.LayoutModified = True
        return res
    if action == "animate":
        # Camera animator: the camera moves through saved views while the simulation runs (e.g. for a video)
        import vcExecutor as vx
        steps = a.get("steps")
        if not isinstance(steps, list) or not steps:
            raise ValueError("Parameter 'steps' is missing: list of {view, delay_s, smooth}.")
        anim = next((i for i in w.LayoutItems if type(i).__name__ == "vcViewAnimation"), None)
        if anim is None:
            anim = w.createLayoutItem(vc.vcLayoutItemType.VIEW_ANIMATION)
        main = anim.Program.MainRoutine
        main.clear()
        for st in steps:
            vname = _need(st, "view")
            if w.findView(vname) is None:
                raise ValueError("View not found: %s. Save it first with action=save." % vname)
            s = main.createStatement(vx.vcStatementType.VIEW)
            _find_prop(s, "View").Value = vname
            _find_prop(s, "Delay").Value = float(st.get("delay_s", 2.0))
            _find_prop(s, "Smooth").Value = bool(st.get("smooth", True))
        w.LayoutModified = True
        return {"camera_animation": [{"view": _find_prop(s, "View").Value, "delay_s": _find_prop(s, "Delay").Value,
                                      "smooth": _find_prop(s, "Smooth").Value} for s in main.Statements],
                "note": "The camera follows these views when the simulation runs; record it with vc_simulation_run video."}
    name = _need(a, "name")
    if action == "save":
        v = w.findView(name)
        if v is not None:
            w.deleteView(v)
        v = w.createView(name)
        sh = a.get("shading")
        if sh:
            key = sh.upper()
            if not hasattr(vc.vcRenderShadingMode, key):
                raise ValueError("Unknown shading '%s'. Allowed: %s" % (sh, [n for n in dir(vc.vcRenderShadingMode) if n.isupper()]))
            v.RenderShadingMode = getattr(vc.vcRenderShadingMode, key)
        if a.get("edges") is not None:
            v.EdgeShadingMode = vc.vcEdgeShadingMode.NO_EDGES if not a["edges"] else next(
                getattr(vc.vcEdgeShadingMode, n) for n in dir(vc.vcEdgeShadingMode) if n.isupper() and n != "NO_EDGES")
        w.LayoutModified = True
        return {"saved": _view_info(v), "note": "The view stores the current camera; it is saved with the layout."}
    v = w.findView(name)
    if v is None:
        raise ValueError("View not found: %s. Available: %s" % (name, [x.Name for x in w.Views]))
    if action == "use":
        w.useView(v, float(a.get("time_s") or 0.0))
        _app().render()
        return {"used": v.Name}
    if action == "delete":
        w.deleteView(v)
        w.LayoutModified = True
        return {"deleted": name}
    raise ValueError("Unknown action. Allowed: list, save, use, delete")


def view_animation_enabled(a):
    """Switches the camera animators of the layout on or off; returns the previous state (for restoring after a run)."""
    w = _world()
    items = [i for i in w.LayoutItems if type(i).__name__ == "vcViewAnimation"]
    previous = []
    for it in items:
        p = _find_prop(it, "IsEnabled")
        previous.append(bool(p.Value))
        if a.get("enabled") is not None:
            p.Value = bool(a["enabled"])
    return {"animators": len(items), "previous": previous, "enabled": [bool(_find_prop(i, "IsEnabled").Value) for i in items]}


def view_animation_restore(a):
    w = _world()
    items = [i for i in w.LayoutItems if type(i).__name__ == "vcViewAnimation"]
    for it, v in zip(items, a.get("previous") or []):
        _find_prop(it, "IsEnabled").Value = bool(v)
    return {"restored": len(items)}


def layers(a):
    """Display layers (frames, positions, dimensions, annotations, traces ...): list or switch visibility/selection."""
    lm = _app().LayerManager
    changes = a.get("set") or {}
    changed = {}
    for name, opts in changes.items():
        layer = next((l for l in lm.Layers if l.Name.lower() == name.lower()), None)
        if layer is None:
            raise ValueError("Layer not found: %s" % name)
        if isinstance(opts, bool):
            opts = {"visible": opts}
        for key, attr in (("visible", "Visibility"), ("selectable", "Selectable"), ("snappable", "Snappable"),
                          ("collision", "CollisionDetectable")):
            if key in opts:
                setattr(layer, attr, bool(opts[key]))
        changed[layer.Name] = True
    if changed:
        _app().render()
    res = {"visible": [l.Name for l in lm.Layers if l.Visibility],
           "hidden": [l.Name for l in lm.Layers if not l.Visibility]}
    if changed:
        res["changed"] = list(changed)
    return res


# ---------------------------------------------------------------- Materials

def _color(v):
    """[r, g, b] with values 0..1 or 0..255, or '#rrggbb'."""
    if isinstance(v, str):
        s = v.lstrip("#")
        if len(s) != 6:
            raise ValueError("Colour must be '#rrggbb' or [r, g, b].")
        v = [int(s[i:i + 2], 16) for i in (0, 2, 4)]
    vals = [float(x) for x in v][:3]
    if any(x > 1.0 for x in vals):
        vals = [x / 255.0 for x in vals]
    return vals


def _material_info(m):
    d = m.Diffuse
    return {"name": m.Name, "diffuse": [_r(d.R), _r(d.G), _r(d.B)] if hasattr(d, "R") else str(d),
            "opacity": _r(m.Opacity), "texture": bool(m.Texture) if hasattr(m, "Texture") else False}


def _material_auto_name(color, opacity=None):
    r, g, b = _color(color)
    name = "mcp_%02x%02x%02x" % (int(round(r * 255)), int(round(g * 255)), int(round(b * 255)))
    if opacity is not None and float(opacity) < 1.0:
        name += "_o%02d" % int(round(float(opacity) * 100))
    return name


def _material_for(spec):
    """Material from a name, a colour ([r,g,b] or '#rrggbb') or {color, opacity, name}; colours create (or reuse) a
    material named after the colour. None for no spec."""
    if spec is None or spec == "":
        return None
    app = _app()
    if isinstance(spec, str) and not spec.startswith("#"):
        m = app.findMaterial(spec)
        if m is None:
            raise ValueError("Material not found: %s (give a colour such as [0.8, 0.1, 0.1] or '#cc1a1a' to create one)." % spec)
        return m
    if isinstance(spec, dict):
        color, opacity, name = spec.get("color") or spec.get("rgb"), spec.get("opacity"), spec.get("name")
    else:
        color, opacity, name = spec, None, None
    if color is None:
        if name:
            return _material_for(name)
        raise ValueError("Material spec needs a name or a color: %r" % (spec,))
    name = name or _material_auto_name(color, opacity)
    m = app.findMaterial(name)
    if m is None:
        m = app.createMaterial(name)
        r, g, b = _color(color)
        for attr in ("Diffuse", "Ambient"):
            c = getattr(m, attr)
            c.R, c.G, c.B = r, g, b
            setattr(m, attr, c)
        if opacity is not None:
            m.Opacity = max(0.0, min(1.0, float(opacity)))
    return m


def _material_replace(a):
    """Replaces a material on all nodes and features (optionally only of some components)."""
    app = _app()
    src = app.findMaterial(_need(a, "from"))
    if src is None:
        raise ValueError("Material not found: %s" % a["from"])
    dst = _material_for(_need(a, "to"))
    comps = [_comp(n) for n in a["components"]] if a.get("components") else list(_world().Components)
    nodes_changed = features_changed = 0
    touched = []
    for c in comps:
        hit = False
        for nd in [c] + _all_nodes(c):
            try:
                if nd.NodeMaterial is not None and nd.NodeMaterial.Name == src.Name:
                    nd.NodeMaterial = dst
                    nodes_changed += 1
                    hit = True
            except Exception:
                pass
            try:
                for f in _all_features(nd.RootFeature):
                    m = getattr(f, "Material", None)
                    if m is not None and m.Name == src.Name:
                        f.Material = dst
                        features_changed += 1
                        hit = True
            except Exception:
                pass
        if hit:
            touched.append(c.Name)
            try:
                c.rebuild()
            except Exception:
                pass
    _world().LayoutModified = True
    _app().render()
    return {"from": src.Name, "to": dst.Name, "components": len(touched), "nodes": nodes_changed, "features": features_changed,
            "changed_components": touched[:50]}


def materials(a):
    """Materials: list (filter), create or change (colour, opacity, texture), assign to a component or one of its nodes."""
    app = _app()
    action = (a.get("action") or "list").lower()
    if a.get("color") is None and a.get("rgb") is not None:
        a = dict(a, color=a["rgb"])
    if a.get("opacity") is None and a.get("alpha") is not None:
        a = dict(a, opacity=a["alpha"])
    if action == "list":
        flt = (a.get("filter") or "").lower()
        ms = [m for m in app.Materials if flt in m.Name.lower()]
        return {"count": len(ms), "materials": [_material_info(m) for m in ms[:200]]}
    if action == "replace":
        return _material_replace(a)
    if action in ("create", "set"):
        name = a.get("name")
        if not name and action == "create" and a.get("color") is not None:
            name = _material_auto_name(a["color"], a.get("opacity"))
        if not name:
            raise ValueError("Parameter 'name' is missing.")
        m = app.findMaterial(name)
        created = m is None
        if created:
            if action == "set":
                raise ValueError("Material not found: " + name)
            m = app.createMaterial(name)
        if a.get("color") is not None:
            r, g, b = _color(a["color"])
            for attr in ("Diffuse", "Ambient"):
                c = getattr(m, attr)
                c.R, c.G, c.B = r, g, b
                setattr(m, attr, c)
        if a.get("opacity") is not None:
            op = float(a["opacity"])
            m.Opacity = max(0.0, min(1.0, op / 100.0 if op > 1.0 else op))
        if a.get("texture"):
            import os
            path = os.path.abspath(os.path.expandvars(a["texture"]))
            if not os.path.exists(path):
                raise ValueError("File not found: " + path)
            m.Texture = vc.vcBitmap.loadBitmap("file:///" + path.replace("\\", "/"))
        return {"created": created, "material": _material_info(m)}
    if action == "assign":
        m = app.findMaterial(_need(a, "material"))
        if m is None:
            raise ValueError("Material not found: " + a["material"])
        c = _comp(a.get("component"))
        target = c
        if a.get("node"):
            target = c.findNode(a["node"])
            if target is None:
                raise ValueError("Node not found in %s: %s" % (c.Name, a["node"]))
        target.NodeMaterial = m
        if a.get("inherit") is not None:
            target.MaterialInheritance = vc.vcMaterialInheritance.FORCE_INHERIT if a["inherit"] else target.MaterialInheritance
        c.World.LayoutModified = True
        _app().render()
        return {"component": c.Name, "node": target.Name, "material": m.Name}
    raise ValueError("Unknown action. Allowed: list, create, set, assign, replace")


# ---------------------------------------------------------------- Annotations and dimensions (3D)

def _point(v, comp=None):
    m = vc.vcMatrix.new()
    m.translateAbs(float(v[0]), float(v[1]), float(v[2]) if len(v) > 2 else 0.0)
    return m


def annotations(a):
    """3D annotations (text labels with a leader line) and dimensions in the layout."""
    w = _world()
    action = (a.get("action") or "list").lower()
    if action == "list":
        out = []
        for it in w.LayoutItems:
            t = type(it).__name__
            if t == "vcAnnotation":
                p = it.Position.P
                out.append({"name": it.Name, "kind": "annotation", "text": it.Text, "at": [_r(p.X), _r(p.Y), _r(p.Z)],
                            "attached_to": it.Node.Name if it.LockToNode and it.Node is not None else None})
            elif t == "vcDimension":
                out.append({"name": it.Name, "kind": "dimension", "length_mm": _r(it.Dimension),
                            "from": it.Node1.Name if it.Node1 is not None else None,
                            "to": it.Node2.Name if it.Node2 is not None else None})
        return {"items": out}
    if action == "annotate":
        it = w.createLayoutItem(vc.vcLayoutItemType.ANNOTATION)
        it.Name = a.get("name") or "Annotation"
        it.Text = str(_need(a, "text"))
        node = None
        if a.get("component"):
            node = _comp(a["component"])
        at = a.get("at") or [0, 0, 0]
        if node is not None:
            it.LockToNode = True
            it.Node = node
            it.Position = _point(at)          # relative to the component
            world_at = node.WorldPositionMatrix * _point(at)
        else:
            it.Position = _point(at)
            world_at = _point(at)
        label = a.get("label_at")
        if label is None:
            p = world_at.P
            label = [p.X + 200, p.Y, p.Z + 300]
        it.Location = _point(label)
        if a.get("height"):
            it.Height = float(a["height"])
        w.LayoutModified = True
        _app().render()
        return {"created": it.Name, "kind": "annotation"}
    if action == "dimension":
        it = w.createLayoutItem(vc.vcLayoutItemType.DIMENSION)
        it.Name = a.get("name") or "Dimension"
        c1 = _comp(a["from_component"]) if a.get("from_component") else None
        c2 = _comp(a["to_component"]) if a.get("to_component") else None
        p1 = a.get("from") or [0, 0, 0]
        p2 = a.get("to") or [0, 0, 0]
        anchor = c1 or c2
        if anchor is None:
            # points in world coordinates: anchor both ends to the first component of the layout is not possible,
            # so a helper is not created; use the world root node
            raise ValueError("Give from_component and/or to_component (points are relative to them).")
        it.Node1 = c1 or anchor
        it.Node2 = c2 or anchor
        it.Position1 = _point(p1)
        it.Position2 = _point(p2)
        it.update()
        loc = a.get("label_at")
        if loc is not None:
            it.Location = _point(loc)
        if a.get("height"):
            it.Height = float(a["height"])
        w.LayoutModified = True
        _app().render()
        return {"created": it.Name, "kind": "dimension", "length_mm": _r(it.Dimension)}
    if action == "delete":
        name = _need(a, "name")
        it = w.findLayoutItem(name)
        if it is None or type(it).__name__ not in ("vcAnnotation", "vcDimension"):
            raise ValueError("No annotation or dimension named " + name)
        it.delete()
        w.LayoutModified = True
        return {"deleted": name}
    raise ValueError("Unknown action. Allowed: list, annotate, dimension, delete")


# ---------------------------------------------------------------- Component scripts (Python 3 behaviours)

def _script_edits(src, a, label):
    """Applies the edits of vc_component_script action=replace to src; all or nothing.
    Kinds: {old, new, replace_all} (unique text), {from_line, to_line, new} (line numbers of the script BEFORE this call,
    applied first, bottom-up, must not overlap), {begin, end, new, keep_markers} (lines between two unique marker lines)."""
    edits = list(a.get("edits") or [])
    first = {k: a[k] for k in ("old", "from_line", "to_line", "begin", "end", "replace_all", "keep_markers") if a.get(k) is not None}
    if first:
        first["new"] = a.get("new") or ""
        edits = [first] + edits
    if not edits:
        raise ValueError("replace needs old/new, from_line/to_line/new, begin/end/new or edits=[...].")
    report = [None] * len(edits)
    lines = src.split("\n")
    # 1. line ranges (numbers refer to the script as it was before this call)
    ranges = []
    for i, e in enumerate(edits):
        if e.get("from_line") is None and e.get("to_line") is None:
            continue
        lo = int(e.get("from_line") or e.get("to_line"))
        hi = int(e.get("to_line") or lo)
        if lo < 1 or hi < lo - 1 or hi > len(lines):
            raise ValueError("Edit %d: line range %d-%d is outside the script (1-%d) of %s (nothing was changed). "
                             "to_line = from_line - 1 inserts before from_line." % (i + 1, lo, hi, len(lines), label))
        ranges.append((lo, hi, i, e))
    ranges.sort(key=lambda r: r[0])
    for (lo1, hi1, i1, _), (lo2, hi2, i2, _) in zip(ranges, ranges[1:]):
        if lo2 <= hi1:
            raise ValueError("Edits %d and %d overlap (lines %d-%d and %d-%d); nothing was changed." % (i1 + 1, i2 + 1, lo1, hi1, lo2, hi2))
    for lo, hi, i, e in reversed(ranges):
        new = e.get("new") or ""
        removed = lines[lo - 1:hi]
        new_lines = new.split("\n") if new != "" else []
        if new_lines and new.endswith("\n"):
            new_lines = new_lines[:-1]
        lines[lo - 1:hi] = new_lines
        report[i] = {"edit": i + 1, "kind": "lines", "lines": [lo, hi], "removed": len(removed), "inserted": len(new_lines),
                     "removed_first": removed[0][:80] if removed else None}
    src = "\n".join(lines)
    # 2. marker blocks and text edits, in the given order
    for i, e in enumerate(edits):
        if report[i] is not None:
            continue
        new = e.get("new")
        if new is None:
            new = ""
        if e.get("begin") is not None or e.get("end") is not None:
            bm, em = e.get("begin"), e.get("end")
            if not bm or not em:
                raise ValueError("Edit %d: begin and end markers are both needed (nothing was changed)." % (i + 1))
            ls = src.split("\n")
            hits = [k for k, t in enumerate(ls) if bm in t]
            if len(hits) != 1:
                raise ValueError("Edit %d: begin marker %r found on %d lines of %s; it must be on exactly one (nothing was changed)."
                                 % (i + 1, bm, len(hits), label))
            b0 = hits[0]
            e0 = next((k for k in range(b0 + 1, len(ls)) if em in ls[k]), None)
            if e0 is None:
                raise ValueError("Edit %d: end marker %r not found after line %d of %s (nothing was changed)." % (i + 1, em, b0 + 1, label))
            keep = e.get("keep_markers", True) is not False
            new_lines = new.split("\n") if new != "" else []
            if new_lines and new.endswith("\n"):
                new_lines = new_lines[:-1]
            if keep:
                ls[b0 + 1:e0] = new_lines
            else:
                ls[b0:e0 + 1] = new_lines
            src = "\n".join(ls)
            report[i] = {"edit": i + 1, "kind": "block", "lines": [b0 + 1, e0 + 1], "markers_kept": keep, "inserted": len(new_lines)}
            continue
        old = e.get("old")
        if not old:
            raise ValueError("Edit %d: give old (text), from_line/to_line or begin/end." % (i + 1))
        n = src.count(old)
        if n == 0:
            raise ValueError("Edit %d: old text not found in %s (nothing was changed): %r" % (i + 1, label, old[:120]))
        if n > 1 and not e.get("replace_all"):
            raise ValueError("Edit %d: old text occurs %d times in %s; make it unique (more context), use begin/end markers or "
                             "from_line/to_line, or set replace_all (nothing was changed): %r" % (i + 1, n, label, old[:120]))
        line = src[:src.index(old)].count("\n") + 1
        src = src.replace(old, new) if e.get("replace_all") else src.replace(old, new, 1)
        report[i] = {"edit": i + 1, "kind": "text", "line": line, "occurrences": n if e.get("replace_all") else 1}
    return src, report


# ---------------------------------------------------------------- Runtime state of component scripts

_SCRIPT_OWNER_CODE = None
_MISSING = object()


def _script_owner(d):
    """(component, script behaviour) of a script module. VC's getComponent()/getBehavior() find the script through the
    globals of the calling frame, so evaluating them with the module's globals answers for that module."""
    global _SCRIPT_OWNER_CODE
    if _SCRIPT_OWNER_CODE is None:
        _SCRIPT_OWNER_CODE = compile("(__import__('vcCore').getComponent(), __import__('vcCore').getBehavior())", "<vcmcp>", "eval")
    try:
        return eval(_SCRIPT_OWNER_CODE, d)
    except Exception:
        return None, None


def _script_modules():
    import sys
    for m in list(sys.modules.values()):
        d = getattr(m, "__dict__", None)
        if isinstance(d, dict) and "__vcInstancePointer__" in d and "_vcmcp_code_file" not in d:
            yield d


def _find_script_module(comp_name, script_name=None):
    """Globals (module dict) of the running script of a component: (dict, component, behaviour)."""
    c = _comp(comp_name)
    found = []
    for d in _script_modules():
        oc, ob = _script_owner(d)
        if oc is None or ob is None:
            continue
        try:
            same = oc == c or oc.Name == c.Name
        except Exception:
            same = False
        if same:
            found.append((d, oc, ob))
    if script_name:
        found = [f for f in found if f[2].Name == script_name]
    if not found:
        names = [b.Name for b in c.Behaviors if "PYTHON_SCRIPT" in str(b.Type)]
        if not names:
            raise ValueError("%s has no Python script behaviour." % c.Name)
        why = []
        for b in c.Behaviors:
            if "PYTHON_SCRIPT" not in str(b.Type) or (script_name and b.Name != script_name):
                continue
            # (vcBehavior.Enabled is False for every behaviour while the simulation is not running: no criterion)
            if "PYTHON2" in str(getattr(b, "Language", "")).upper():
                why.append("%s is a Python 2 script" % b.Name)
        raise ValueError("No loaded script module found for %s%s (scripts: %s). VC loads a script when it is set or the layout is "
                         "loaded; Python 2 scripts are not supported.%s" % (c.Name, "." + script_name if script_name else "", names,
                                                                             (" " + "; ".join(why) + ".") if why else ""))
    if len(found) > 1:
        raise ValueError("%s has several scripts (%s); give the script name." % (c.Name, [f[2].Name for f in found]))
    return found[0]


def _reload_scripts(comp_name, script_name=None):
    """Makes VC load (again) the enabled Python 3 scripts of a component: assigning the same text does nothing, a changed
    text and back loads the module. Only at simulation time 0 (changing a script during a pause breaks the scheduler)."""
    try:
        if vc.getSimulation().SimTime > 0:
            return []
    except Exception:
        pass
    c = _comp(comp_name)
    done = []
    for b in c.Behaviors:
        if "PYTHON_SCRIPT" not in str(b.Type) or (script_name and b.Name != script_name):
            continue
        if "PYTHON2" in str(getattr(b, "Language", "")).upper():
            continue
        s = b.Script
        b.Script = s + "\n"
        b.Script = s
        done.append(b.Name)
    return done


def _value_json(v, limit=2000):
    import json
    try:
        s = json.dumps(v)
        if len(s) <= limit:
            return v
    except Exception:
        pass
    r = repr(v)
    return r if len(r) <= limit else r[:limit] + "... (%d characters)" % len(r)


def _script_variables(d):
    import types
    skip = set(dir(vc)) | set(dir(__builtins__) if not isinstance(__builtins__, dict) else __builtins__.keys())
    variables, functions = {}, []
    for k, v in list(d.items()):
        if k.startswith("_") or k in skip:
            continue
        if isinstance(v, types.ModuleType) or isinstance(v, type):
            continue
        if callable(v):
            if getattr(v, "__module__", None) == d.get("__name__"):
                functions.append(k)
            continue
        variables[k] = _value_json(v, 300)
    return variables, functions


def script_eval(a):
    """Evaluates an expression (or runs statements) inside the running component script, with its globals:
    module variables, functions, and getComponent()/getBehavior() of that script."""
    import io
    import contextlib
    d, c, b = _find_script_module(a.get("component"), a.get("name") or a.get("script"))
    sim = vc.getSimulation()
    res = {"component": c.Name, "script": b.Name, "simulation_time_s": _r(sim.SimTime)}
    code, expr = a.get("code"), a.get("expr")
    if code:
        buf = io.StringIO()
        try:
            with contextlib.redirect_stdout(buf):
                exec(compile(code, "<%s.%s>" % (c.Name, b.Name), "exec"), d)
        except Exception as e:
            raise ValueError("%s: %s (output so far: %s)" % (type(e).__name__, e, buf.getvalue()[-500:])) from None
        res["output"] = buf.getvalue()[-4000:]
    if expr:
        try:
            v = eval(compile(expr, "<%s.%s>" % (c.Name, b.Name), "eval"), d)
        except Exception as e:
            raise ValueError("%s: %s" % (type(e).__name__, e)) from None
        res["value"] = _value_json(v)
        res["type"] = type(v).__name__
    if not code and not expr:
        res["variables"], res["functions"] = _script_variables(d)
    return res


def _watch_sample():
    import builtins
    st = getattr(builtins, "_vcmcp_watch", None)
    if not st:
        return
    try:
        t = round(vc.getSimulation().SimTime, 4)
    except Exception:
        return
    for e in st["entries"]:
        try:
            v = eval(e["code"], e["d"])
            key = repr(v)
        except Exception as ex:
            v = key = "error: %s: %s" % (type(ex).__name__, ex)
        if key == e["last"]:
            continue
        e["last"] = key
        e["changes"] += 1
        if len(e["samples"]) < st["max"]:
            e["samples"].append([t, _value_json(v, 300)])
        else:
            e["final"] = [t, _value_json(v, 300)]


def _watch_uninstall():
    try:
        from vcInfra import vcScheduler as S
        S.instance.__dict__.pop("run_all_until_boundary", None)
        S.instance.__dict__.pop("run_single_until_boundary", None)
    except Exception:
        pass


def script_watch(a):
    """Watches expressions in running component scripts during a simulation run: the values are read after every step
    of VC's script scheduler, and each change is recorded with its simulation time (no helper component needed)."""
    import builtins
    action = (a.get("action") or "status").lower()
    st = getattr(builtins, "_vcmcp_watch", None)
    if action == "start":
        _watch_uninstall()
        entries, reloaded = [], []
        for spec in a.get("watch") or []:
            if isinstance(spec, str):
                comp, sep, expr = spec.partition(":")
                if not sep:
                    raise ValueError("watch entry %r: use \"Component: expression\" or {component, expr}." % spec)
                spec = {"component": comp.strip(), "expr": expr.strip()}
            expr = _need(spec, "expr")
            try:
                d, c, b = _find_script_module(spec.get("component"), spec.get("script"))
            except ValueError as ex:
                # VC has not loaded this script (yet): load it once like setting the script does, then try again
                if "No loaded script module" not in str(ex) or not _reload_scripts(spec.get("component"), spec.get("script")):
                    raise
                d, c, b = _find_script_module(spec.get("component"), spec.get("script"))
                reloaded.append(c.Name)
            try:
                code = compile(expr, "<watch>", "eval")
            except SyntaxError as ex:
                raise ValueError("watch expression %r: %s" % (expr, ex)) from None
            entries.append({"label": spec.get("label") or "%s: %s" % (c.Name, expr), "code": code, "d": d, "last": _MISSING,
                            "samples": [], "changes": 0})
        if not entries:
            raise ValueError("watch is empty.")
        builtins._vcmcp_watch = {"entries": entries, "max": max(10, min(5000, int(a.get("max_samples") or 300)))}
        from vcInfra import vcScheduler as S
        inst = S.instance
        orig_all = type(inst).run_all_until_boundary
        orig_single = type(inst).run_single_until_boundary

        def run_all():
            try:
                return orig_all(inst)
            finally:
                _watch_sample()

        def run_single(script):
            try:
                return orig_single(inst, script)
            finally:
                _watch_sample()
        inst.run_all_until_boundary = run_all
        inst.run_single_until_boundary = run_single
        _watch_sample()
        res = {"watching": [e["label"] for e in entries]}
        if reloaded:
            res["reloaded"] = reloaded
        return res
    if action == "stop":
        _watch_uninstall()
        builtins._vcmcp_watch = None
        if not st:
            return {"watch": []}
        out = []
        for e in st["entries"]:
            o = {"label": e["label"], "changes": e["changes"], "samples": e["samples"]}
            if "final" in e:
                o["truncated"] = "only the first %d changes are listed; last value: t=%s %s" % (st["max"], e["final"][0], e["final"][1])
            out.append(o)
        return {"watch": out}
    return {"active": bool(st), "entries": [e["label"] for e in st["entries"]] if st else []}


def component_script(a):
    """Reads, creates, changes or deletes a Python script behaviour of a component (component logic that runs
    during the simulation: OnStart, OnRun, OnSignal ...)."""
    c = _comp(a.get("component"))
    action = (a.get("action") or "list").lower()
    scripts = [b for b in c.Behaviors if "PYTHON_SCRIPT" in str(b.Type)]
    if action == "list":
        return {"component": c.Name, "scripts": [{"name": b.Name, "language": str(b.Language).split(".")[-1],
                                                   "lines": len(b.Script.splitlines())} for b in scripts]}
    name = a.get("name") or "PythonScript"
    b = next((x for x in scripts if x.Name == name), None)
    if b is None and not a.get("name") and len(scripts) == 1 and action != "set":
        b, name = scripts[0], scripts[0].Name
    if action == "get":
        if b is None:
            raise ValueError("Script not found: %s. Available: %s" % (name, [x.Name for x in scripts]))
        res = {"component": c.Name, "name": b.Name, "language": str(b.Language).split(".")[-1]}
        lines = b.Script.split("\n")
        lo, hi = a.get("from_line"), a.get("to_line")
        if a.get("numbered") or lo is not None or hi is not None:
            lo = max(1, int(lo or 1))
            hi = min(len(lines), int(hi or len(lines)))
            res["lines"] = "\n".join("%4d| %s" % (k, lines[k - 1]) for k in range(lo, hi + 1))
            res["range"] = [lo, hi]
            res["total_lines"] = len(lines)
            res["note"] = "Line numbers are for reading only; edit with action=replace (from_line/to_line, begin/end markers or old/new)."
        else:
            res["script"] = b.Script
        return res
    replaced = None
    if action in ("replace", "replace_lines", "replace_block"):
        if b is None:
            raise ValueError("Script not found: %s. Available: %s" % (name, [x.Name for x in scripts]))
        src, replaced = _script_edits(b.Script, a, "%s.%s" % (c.Name, b.Name))
        a = dict(a, script=src)
        action = "set"
    if action == "set":
        src = a.get("script")
        warnings = []
        if src is not None:
            # syntax check BEFORE setting: a broken script is otherwise only reported when the simulation starts
            try:
                compile(src, "%s/%s" % (c.Name, name), "exec")
            except SyntaxError as e:
                raise ValueError("Syntax error in %s.%s line %s: %s: %s" % (c.Name, name, e.lineno, e.msg, (e.text or "").strip())) from None
            if "def OnRun" in src and "async def OnRun" not in src:
                warnings.append("OnRun must be 'async def OnRun()'; VC only schedules the async version.")
            if "ActiveWorld" in src:
                warnings.append("In component scripts use vc.getWorld() / vc.getComponent(), not app.WorldManager.ActiveWorld.")
            if "time.sleep" in src:
                warnings.append("Use 'await vc.delay(seconds)' instead of time.sleep (which blocks VC).")
        created = b is None
        if created:
            b = c.createBehavior(vb.vcBehaviorType.PYTHON_SCRIPT, name)
        recompiled = False
        if src is not None:
            if not created and b.Script == src:
                # VC does not recompile a script whose text is unchanged (module constants keep their old values):
                # change the text and set it back
                b.Script = src + "\n"
                recompiled = True
            b.Script = src
        c.World.LayoutModified = True
        res = {"component": c.Name, "name": b.Name, "created": created, "lines": len(b.Script.splitlines()),
               "note": "The script runs during the simulation; its print() output and errors: vc_get_messages contains='%s'." % c.Name}
        if warnings:
            res["warnings"] = warnings
        if replaced is not None:
            res["replaced"] = replaced
        if recompiled:
            res["recompiled"] = "The text was unchanged; the script was recompiled anyway (VC skips that for identical text)."
        return res
    if action == "delete":
        if b is None:
            raise ValueError("Script not found: " + name)
        b.delete()
        return {"component": c.Name, "deleted": name}
    raise ValueError("Unknown action. Allowed: list, get, set, replace (replace_lines, replace_block), delete")


# ---------------------------------------------------------------- Geometry: statistics and simplification

def _triangle_sets(feature, out):
    try:
        cont = getattr(feature, "Geometry", None)
        if cont is not None:
            for gs in cont.GeometrySets:
                if hasattr(gs, "TriangleCount"):
                    out.append(gs)
    except Exception:
        pass
    for ch in feature.Children:
        _triangle_sets(ch, out)


def _component_sets(c):
    out = []
    nodes = [c] + [n for n in _all_nodes(c) if n != c]
    for n in nodes:
        _triangle_sets(n.RootFeature, out)
    return out


def _all_nodes(node):
    res = [node]
    for ch in node.Children:
        if isinstance(ch, vc.vcComponent):
            continue        # attached components count separately
        res += _all_nodes(ch)
    return res


def geometry(a):
    """Geometry statistics (triangles per component) and simplification after a CAD import."""
    action = (a.get("action") or "info").lower()
    if action == "copy":
        # VC's cloneGeometrySets copies FROM the container it is called on TO the argument; the other way round copies
        # nothing and says nothing. This action makes the direction explicit.
        import vcFeatures as vf
        src_c = _comp(_need(a, "from_component"))
        src_f, _ = _find_feature(src_c, _need(a, "from_feature"))
        dst_c = _comp(a.get("to_component") or src_c.Name)
        to_name = a.get("to_feature") or (src_f.Name + "_copy")
        try:
            dst_f, _ = _find_feature(dst_c, to_name)
        except ValueError:
            dst_f = dst_c.RootFeature.create(vf.vcFeatureType.GEOMETRY, _unique_feature_name(dst_c, to_name))
        if type(src_f).__name__ != "vcGeometryFeature" or type(dst_f).__name__ != "vcGeometryFeature":
            raise ValueError("copy works between geometry features (type Geometry).")
        before = dst_f.Geometry.GeometrySetCount
        off = _matrix(a.get("offset") or {})
        src_f.Geometry.cloneGeometrySets(dst_f.Geometry, off)
        dst_c.rebuild()
        added = dst_f.Geometry.GeometrySetCount - before
        if added <= 0:
            raise ValueError("Nothing was copied (source has %d geometry sets)." % src_f.Geometry.GeometrySetCount)
        return {"from": "%s/%s" % (src_c.Name, src_f.Name), "to": "%s/%s" % (dst_c.Name, dst_f.Name), "geometry_sets_added": added}
    if action == "info":
        names = a.get("components")
        comps = [_comp(n) for n in names] if names else list(_world().Components)
        rows = []
        for c in comps:
            sets = _component_sets(c)
            rows.append({"component": c.Name, "triangles": sum(s.TriangleCount for s in sets), "sets": len(sets)})
        rows.sort(key=lambda r: -r["triangles"])
        return {"total_triangles": sum(r["triangles"] for r in rows), "components": rows[:100]}
    c = _comp(a.get("component"))
    if action == "simplify":
        quality = float(a.get("quality", 50))
        max_error = float(a.get("max_error_mm", 1.0))
        sets = _component_sets(c)
        before = sum(s.TriangleCount for s in sets)
        for s in sets:
            s.decimate(quality, max_error)
            s.update()
        c.rebuild()
        after = sum(s.TriangleCount for s in _component_sets(c))
        c.World.LayoutModified = True
        _app().render()
        return {"component": c.Name, "triangles_before": before, "triangles_after": after,
                "note": "Not undoable; save the layout before simplifying."}
    if action == "merge_points":
        tol = float(a.get("tolerance_mm", 0.01))
        sets = _component_sets(c)
        for s in sets:
            s.mergePoints(tol)
            s.update()
        c.rebuild()
        return {"component": c.Name, "sets": len(sets), "tolerance_mm": tol}
    if action == "collapse":
        # merges the feature tree of each node into plain geometry (fewer features, faster loading)
        count = 0
        for n in _all_nodes(c):
            for f in list(n.RootFeature.Children):
                try:
                    f.collapse()
                    count += 1
                except Exception:
                    pass
        c.rebuild()
        c.World.LayoutModified = True
        return {"component": c.Name, "collapsed_features": count}
    raise ValueError("Unknown action. Allowed: info, simplify, merge_points, collapse")


# ---------------------------------------------------------------- Statistics dashboard (charts)

def _dashboard():
    ds = vc.vcStatisticsDashboard.Dashboards
    if not ds:
        raise ValueError("No statistics dashboard available.")
    return ds[0]


def _chart_info(ch):
    # NOTE: do not read DataType on empty charts: it raises for the placeholder value -1.
    series = []
    for se in ch.Series:
        try:
            prop = se.Property
            series.append({"name": se.Name, "property": prop.Name if prop is not None else None,
                           "components": [c.Name for c in se.Components]})
        except Exception:
            series.append({"name": se.Name})
    return {"name": ch.Name, "type": str(ch.ChartType).split(".")[-1], "series": series}


def _find_chart(d, name, tab=None):
    for t in d.Tabs:
        if tab and t.Name != tab:
            continue
        for ch in t.Charts:
            if ch.Name == name:
                return t, ch
    raise ValueError("Chart not found: " + name)


def statistics_dashboard(a):
    """Charts of the statistics dashboard: list, create (bar/line/area/pie of a statistics value of components),
    data (the values collected during the last simulation, optionally as CSV), delete."""
    d = _dashboard()
    action = (a.get("action") or "list").lower()
    if action == "list":
        return {"tabs": [{"name": t.Name, "charts": [_chart_info(ch) for ch in t.Charts if str(ch.ChartType) != "vcChartType.NONE"]}
                         for t in d.Tabs]}
    if action == "create":
        tab = next((t for t in d.Tabs if t.Name == a.get("tab")), None) if a.get("tab") else d.Tabs[0]
        if tab is None:
            tab = d.createTab(a["tab"]) if hasattr(d, "createTab") else d.Tabs[0]
        ctype = (a.get("type") or "bar").upper()
        if not hasattr(vc.vcChartType, ctype) or ctype == "NONE":
            raise ValueError("Unknown chart type. Allowed: bar, line, area, pie")
        place = next((ch for ch in tab.Charts if str(ch.ChartType) == "vcChartType.NONE"), None)
        if place is None:
            # no free tile: switch to the next "Regular" grid layout with more tiles (existing charts are kept)
            used = len(list(tab.Charts))
            for i, lay in enumerate(tab.Layouts):
                if "Regular" in str(lay[0]) and len(lay) - 1 > used:
                    tab.SelectedLayoutIndex = i
                    break
            place = next((ch for ch in tab.Charts if str(ch.ChartType) == "vcChartType.NONE"), None)
            if place is None:
                raise ValueError("The dashboard tab '%s' has no free place for another chart; delete a chart or use another tab." % tab.Name)
        ch = tab.createChart(place, getattr(vc.vcChartType, ctype))
        ch.Name = a.get("name") or "Chart"
        prop_name = a.get("value") or "Utilization"
        comps = [_comp(n) for n in (a.get("components") or [])]
        if not comps:
            raise ValueError("Parameter 'components' is missing (components whose statistics are charted).")
        st = None
        for c in comps:
            st = next((b for b in c.Behaviors if "STATISTICS" in str(b.Type)), None)
            if st is not None:
                break
        if st is None:
            raise ValueError("The components have no Statistics behaviour.")
        prop = _find_prop(st, prop_name)
        if prop is None:
            raise ValueError("Unknown statistics value '%s'. Available: %s" % (prop_name, [p.Name for p in st.Properties][2:40]))
        se = ch.createSeries()
        se.Property = prop
        se.Components = comps
        if a.get("sampling_interval_s"):
            ch.SamplingInterval = float(a["sampling_interval_s"])
        return {"created": _chart_info(ch), "tab": tab.Name,
                "note": "The chart collects data during the next simulation run; read it afterwards with action=data."}
    if action == "data":
        t, ch = _find_chart(d, _need(a, "name"), a.get("tab"))
        rows = [[_r(x) for x in row] for row in ch.DataRows]
        header = ["time_s"] + ["%s %s" % (c.Name, se.Property.Name if se.Property is not None else se.Name)
                               for se in ch.Series for c in se.Components]
        res = {"chart": ch.Name, "columns": header, "row_count": len(rows)}
        path = a.get("csv_path")
        if path:
            import csv, os
            path = os.path.abspath(os.path.expandvars(path))
            os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
            with open(path, "w", newline="", encoding="utf-8-sig") as f:
                wr = csv.writer(f, delimiter=";")
                wr.writerow(header)
                wr.writerows(rows)
            res["csv"] = path
        else:
            res["rows"] = rows[-int(a.get("max_rows", 200)):]
        return res
    if action == "delete":
        t, ch = _find_chart(d, _need(a, "name"), a.get("tab"))
        ch.delete()
        return {"deleted": a["name"]}
    raise ValueError("Unknown action. Allowed: list, create, data, delete")


# ---------------------------------------------------------------- Motion Controller programs (Robotics2)

_R2_STATEMENTS = {
    "joint": "vcJointMotionStatement", "ptp": "vcPtpMotionStatement", "linear": "vcLinearMotionStatement",
    "delay": "vcDelayStatement", "set_output": "vcSetDigitalOutputStatement", "wait_input": "vcWaitDigitalInputStatement",
    "comment": "vcCommentStatement", "call_routine": "vcCallRoutineStatement", "call_program": "vcCallProgramStatement",
    "if": "vcIfStatement", "while": "vcWhileStatement", "switch": "vcSwitchCaseStatement", "break": "vcBreakStatement",
    "continue": "vcContinueStatement", "return": "vcReturnStatement", "halt": "vcHaltStatement",
    "set_base": "vcSetBaseStatement", "set_tool": "vcSetToolStatement", "set_property": "vcSetPropertyStatement",
    "set_state": "vcSetStatisticsStateStatement", "wait_async": "vcWaitAsyncStatement", "group": "vcGroupStatement",
    "motion_sync": "vcMotionSyncStatement", "program_sync": "vcProgramSyncStatement",
}


def _r2(c):
    pe = next((b for b in c.Behaviors if "ROBOTICS2_PROGRAMEXECUTOR" in str(b.Type)), None)
    if pe is None:
        raise ValueError("'%s' has no Program Executor of the Motion Controller (use the vc_robot_* tools for classic robots)." % c.Name)
    return pe, pe.Controller, pe.ProgramManager


def _r2_program(pm, name, create=False):
    if not name:
        p = pm.AutoStartProgram or (pm.Programs[0] if pm.Programs else None)
        if p is None:
            if not create:
                raise ValueError("The component has no program.")
            p = pm.createProgram(name="Program_1")
        return p
    p = pm.findProgram(name)
    if p is None:
        if not create:
            raise ValueError("Program not found: %s. Available: %s" % (name, [x.Name for x in pm.Programs]))
        p = pm.createProgram(name=name)
    return p


def _r2_routine(prog, name, create=False):
    if not name:
        r = prog.MainRoutine
        if r is None:
            r = prog.createRoutine(name="Main")
            prog.MainRoutine = r
        return r
    r = next((x for x in prog.Routines if x.Name == name), None)
    if r is None:
        if not create:
            raise ValueError("Routine not found: %s. Available: %s" % (name, [x.Name for x in prog.Routines]))
        r = prog.createRoutine(name=name)
    return r


def _r2_statement(s):
    d = {"index": s.Index, "type": type(s).__name__[2:].replace("Statement", "")}
    props = {}
    for p in s.Properties:
        v = getattr(p, "Value", None)
        if p.Name == "IsEnabled" and v:
            continue
        props[p.Name] = _short(v)
    if props:
        d["properties"] = props
    t = getattr(s, "ReferencedTarget", None)
    if t is not None:
        if hasattr(t, "InternalDriverValues"):
            d["drivers"] = [_r(v) for i, v in t.InternalDriverValues]
        elif hasattr(t, "PositionMatrix"):
            d["pose"] = _pose(t.PositionMatrix)
    return d


def motion_program(a):
    """Programs of components driven by the new Motion Controller (Program Executor, e.g. planar movers, new robots)."""
    import os
    import vcRobotics2 as r2
    c = _comp(a.get("component"))
    pe, mc, pm = _r2(c)
    action = (a.get("action") or "info").lower()

    if action == "info":
        progs = []
        for p in pm.Programs:
            progs.append({"name": p.Name, "main": p.MainRoutine.Name if p.MainRoutine is not None else None,
                          "routines": [{"name": r.Name, "statements": [_r2_statement(s) for s in r.Scope.Statements]}
                                       for r in p.Routines]})
        return {"component": c.Name, "drivers": [{"name": d.Name, "value": _r(v)} for d, v in zip(mc.Drivers, mc.DriverPositions)],
                "auto_start_program": pm.AutoStartProgram.Name if pm.AutoStartProgram is not None else None, "programs": progs}

    if action == "set_drivers":
        values = a.get("drivers")
        if not isinstance(values, list):
            raise ValueError("Parameter 'drivers' must be a list of values (mm or degrees), one per driver.")
        cur = list(mc.DriverPositions)
        for i, v in enumerate(values):
            if v is not None and i < len(cur):
                cur[i] = float(v)
        mc.DriverPositions = cur
        _app().render()
        return {"component": c.Name, "drivers": [{"name": d.Name, "value": _r(v)} for d, v in zip(mc.Drivers, mc.DriverPositions)]}

    if action == "create_program":
        p = _r2_program(pm, _need(a, "program"), True)
        _r2_routine(p, None, True)
        if a.get("auto_start"):
            pm.AutoStartProgram = p
        return {"component": c.Name, "program": p.Name}

    if action == "delete_program":
        p = _r2_program(pm, _need(a, "program"))
        p.delete()
        return {"component": c.Name, "deleted": a["program"]}

    if action == "auto_start":
        pm.AutoStartProgram = _r2_program(pm, _need(a, "program"))
        return {"component": c.Name, "auto_start_program": pm.AutoStartProgram.Name}

    prog = _r2_program(pm, a.get("program"), action in ("add", "teach"))

    if action in ("add", "teach"):
        r = _r2_routine(prog, a.get("routine"), True)
        if action == "teach":
            kind = (a.get("motion") or "joint").lower()
        else:
            kind = (a.get("statement") or "").lower()
        cls = _R2_STATEMENTS.get(kind)
        if cls is None:
            raise ValueError("Unknown statement '%s'. Allowed: %s" % (kind, sorted(_R2_STATEMENTS)))
        idx = a.get("index")
        tid = getattr(r2, cls).TypeId
        s = r.Scope.createStatement(tid, int(idx)) if idx is not None else r.Scope.createStatement(tid)
        if action == "teach" or kind in ("joint", "ptp", "linear"):
            if a.get("drivers") is not None:
                cur = list(mc.DriverPositions)
                for i, v in enumerate(a["drivers"]):
                    if v is not None and i < len(cur):
                        cur[i] = float(v)
                mc.DriverPositions = cur
            s.readFromController()
            if a.get("velocity_percent") is not None and hasattr(s, "MaxVelocityPercent"):
                try:
                    s.MaxVelocityPercent.Value = str(a["velocity_percent"])
                except Exception:
                    s.MaxVelocityPercent = float(a["velocity_percent"])
        props = dict(a.get("properties") or {})
        if "RoutineReference" in props and isinstance(props["RoutineReference"], str):
            props["RoutineReference"] = _r2_routine(prog, props["RoutineReference"])
        failed = {}
        for k, v in props.items():
            p = _find_prop(s, k)
            try:
                if p is not None:
                    if isinstance(v, (str, int, float, bool)):
                        _set_value(p, v)
                    else:
                        p.Value = v
                else:
                    setattr(s, k, v)
            except Exception as e:
                failed[k] = str(e)
        res = {"component": c.Name, "program": prog.Name, "routine": r.Name, "added": _r2_statement(s)}
        if failed:
            res["failed_properties"] = failed
        return res

    if action in ("delete", "clear"):
        r = _r2_routine(prog, a.get("routine"))
        if action == "clear":
            r.Scope.clearStatements()
        else:
            sts = list(r.Scope.Statements)
            i = int(_need(a, "index"))
            if i < 0 or i >= len(sts):
                raise ValueError("Index out of range 0..%d" % (len(sts) - 1))
            sts[i].delete()
        return {"component": c.Name, "program": prog.Name, "routine": r.Name,
                "statements": [_r2_statement(s) for s in r.Scope.Statements]}

    if action == "save":
        path = os.path.abspath(os.path.expandvars(_need(a, "path")))
        if not path.lower().endswith(".vcprg"):
            path = os.path.splitext(path)[0] + ".vcprg"     # VC only loads program files with this extension
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        pm.saveProgramToFile(prog.Name, path)
        return {"component": c.Name, "program": prog.Name, "file": path,
                "exists": os.path.exists(path), "bytes": os.path.getsize(path) if os.path.exists(path) else 0}

    raise ValueError("Unknown action. Allowed: info, set_drivers, create_program, delete_program, auto_start, add, teach, delete, clear, save, load, copy")


def _product_type(name):
    ptm = _world().ProcessController.ProductTypeManager
    pt = ptm.findProductType(name)
    if pt is None:
        raise ValueError("Product type not found: %s. Available: %s" % (name, [p.Name for p in ptm.ProductTypes]))
    return pt


def _set_distribution(prop, value):
    """Interval properties are distribution expressions: a number or e.g. 'normal(10, 2)'."""
    try:
        prop.Value = float(value)
    except (TypeError, ValueError):
        prop.Value = str(value)


def _creator_info(fc):
    import vcProcessModel as pm
    f = fc.Feed
    mode = str(fc.FeedMode).split(".")[-1].lower()
    d = {"mode": mode}
    if mode == "single":
        d.update({"product_type": f.Part.Name if f.Part is not None else None, "interval": _short(f.Interval.Value), "limit": f.Limit})
    elif mode == "batch":
        d.update({"batch_interval": _r(f.BatchInterval), "looping": f.IsLooping,
                  "batches": [{"product_type": b.Part.Name if b.Part is not None else None, "count": b.Limit,
                               "interval": _short(b.Interval.Value)} for b in f.ProductBatches]})
    elif mode == "distribution":
        entries = []
        for e in f.ProductEntries:
            entries.append({k: _short(getattr(e, k)) for k in dir(e) if not k.startswith("_") and k in ("ProductType", "Probability")})
        d.update({"interval": _short(f.Interval.Value), "limit": f.Limit, "entries": entries})
    elif mode == "table":
        d.update({"rows": [{"time": _r(r.CreationTime), "product_type": r.ProductType.Name if r.ProductType is not None else None}
                           for r in f.ProductRows][:500]})
    return d


def product_creator_mode(a):
    """Sets the feed mode of a Process Modeling feeder with its whole configuration."""
    import vcProcessModel as pm
    c = _comp(a.get("component"))
    fc = next((b for b in c.getBehaviors() if "PRODUCT_CREATOR" in str(b.Type)), None)
    if fc is None:
        raise ValueError("'%s' has no Product Creator (not a Process Modeling feeder)." % c.Name)
    mode = (a.get("mode") or "").lower()
    if not mode:
        return dict(component=c.Name, **_creator_info(fc))
    if mode not in ("single", "batch", "distribution", "table"):
        raise ValueError("mode must be single, batch, distribution or table.")
    fc.FeedMode = getattr(pm.vcFeedMode, mode.upper())
    f = fc.Feed
    if mode == "single":
        if a.get("product_type"):
            f.Part = _product_type(a["product_type"])
        if a.get("interval") is not None:
            _set_distribution(f.Interval, a["interval"])
        if a.get("limit") is not None:
            f.Limit = int(a["limit"])
    elif mode == "batch":
        if a.get("batches") is not None:
            for b in list(f.ProductBatches):
                b.delete()
            for bd in a["batches"]:
                b = f.createBatch()
                b.Part = _product_type(_need(bd, "product_type"))
                b.Limit = int(bd.get("count", 1))
                if bd.get("interval") is not None:
                    _set_distribution(b.Interval, bd["interval"])
        if a.get("batch_interval") is not None:
            f.BatchInterval = float(a["batch_interval"])
        if a.get("looping") is not None:
            f.IsLooping = bool(a["looping"])
    elif mode == "distribution":
        if a.get("entries") is not None:
            for e in list(f.ProductEntries):
                f.removeProductEntry(e)
            for ed in a["entries"]:
                f.createProductEntry(_product_type(_need(ed, "product_type")), float(ed.get("probability", 1.0)))
        if a.get("interval") is not None:
            _set_distribution(f.Interval, a["interval"])
        if a.get("limit") is not None:
            f.Limit = int(a["limit"])
    elif mode == "table":
        if a.get("file"):
            import os
            path = os.path.abspath(os.path.expandvars(a["file"]))
            if not os.path.exists(path):
                raise ValueError("File not found: " + path)
            rows = f.readRowsFromFile("file:///" + path.replace("\\", "/"), False)
            if not rows:
                raise ValueError("No rows could be read from the file (expected an Excel file with time and product type).")
            f.replaceAllRows(rows)
        elif a.get("rows") is not None:
            f.clearRows()
            for rd in a["rows"]:
                f.createRow(_product_type(_need(rd, "product_type")), float(rd.get("time", 0)))
    c.World.LayoutModified = True
    return dict(component=c.Name, **_creator_info(fc))


def select_robot_statement(a):
    """Makes a robot program statement the active selection (as clicking it in the Program Editor does).
    Used by vc_via_solver before it runs VC's 'Solve via path' command on that statement."""
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("'%s' has no Executor." % c.Name)
    r = _routine(ex, a.get("routine"))
    stmts = list(_scope(r, a.get("path")).Statements)
    i = int(_need(a, "index"))
    if i < 0 or i >= len(stmts):
        raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
    s = stmts[i]
    if "Motion" not in type(s).__name__:
        raise ValueError("Statement %d is a %s; the via solver needs a motion statement as goal." % (i, type(s).__name__))
    if i == 0:
        raise ValueError("The goal must not be the first statement: the via path is planned from the previous motion to the goal.")
    app = _app()
    app.RobotSelectionService.ActiveExecutor = ex
    app.SelectionManager.setSelection(s)
    return {"component": c.Name, "routine": r.Name or "Main", "index": i, "statement_count": len(stmts)}


def motion_program_transfer(a):
    """Loads a Motion Controller program from a file or copies one from another component."""
    import os
    c = _comp(a.get("component"))
    pe, mc, pm = _r2(c)
    if a.get("path"):
        path = os.path.abspath(os.path.expandvars(a["path"]))
        if not os.path.exists(path):
            raise ValueError("File not found: " + path)
        res = pm.loadProgramFromFile(path)
        items = list(res) if isinstance(res, (list, tuple)) else [res]
        out = {"component": c.Name, "loaded": getattr(items[0], "Name", str(items[0])) if items else None,
               "programs": [p.Name for p in pm.Programs]}
        if len(items) > 1 and isinstance(items[1], str) and items[1] != out["loaded"]:
            out["renamed_from"] = items[1]        # names must be unique, so VC renames on conflict
        if a.get("auto_start") and items and hasattr(items[0], "Name"):
            pm.AutoStartProgram = items[0]
        return out
    src = _comp(_need(a, "from"))
    spe, smc, spm = _r2(src)
    p = _r2_program(spm, a.get("program"))
    new = pm.copyProgram(p)
    if a.get("auto_start"):
        pm.AutoStartProgram = new
    return {"component": c.Name, "copied_from": src.Name, "program": new.Name, "programs": [x.Name for x in pm.Programs]}

# ---------------------------------------------------------------- Navigation (Process Modeling, Beta)

def _nav_world_behavior():
    """VC keeps the navigation behaviour (vcNavigation) on the world; each navigation controller owns one unit there,
    whose id is the controller's name."""
    b = _world().findBehavior("Navigation")
    return b if b is not None and type(b).__name__ == "vcNavigation" else None


def _nav_controllers():
    """Navigation controller components (Navigation Controller (Beta)): they have the 'Generate Mesh' button."""
    return [c for c in _world().Components
            if _find_prop(c, "Generate Mesh") is not None and c.findBehavior("Pathways") is not None]


def _nav_controller(a):
    ctrls = _nav_controllers()
    if not ctrls:
        raise ValueError("The layout has no navigation controller. Add 'Navigation Controller (Beta)' from the eCatalog "
                         "(Models by Type > Navigation (Beta)).")
    want = a.get("controller")
    if not want:
        return ctrls[0]
    for c in ctrls:
        if c.Name.lower() == str(want).lower():
            return c
    raise ValueError("Navigation controller not found: %s. Available: %s" % (want, ", ".join(c.Name for c in ctrls)))


def _nav_unit(a):
    c = _nav_controller(a)
    b = _nav_world_behavior()
    u = b.findNavUnit(a.get("unit") or c.Name) if b is not None else None
    if u is None:
        raise ValueError("'%s' has no navigation mesh yet. Build it with action=generate (or reset the simulation)." % c.Name)
    return c, b, u


def _connected(c, interface):
    i = c.findBehavior(interface)
    try:
        return [x.Name for x in i.ConnectedComponents] if i is not None else []
    except Exception:
        return []


def _press(c, button):
    p = _find_prop(c, button)
    if p is None:
        raise ValueError("'%s' has no button '%s'." % (c.Name, button))
    p.Value = True       # assigning a value fires the button's OnChanged handler in the component script


_AGENT_PROPS = ("MaxVelocity", "MaxAcceleration", "MaxAngularVelocity", "MaxAngularAcceleration", "Radius", "Height",
                "SeparationWeight", "CollisionQueryRange", "TurnInPlaceThreshold", "CornerAssistWeight",
                "ProximityAssistWeight", "DeadLockTimeout")


def _agent_info(ag):
    out = {}
    for n in _AGENT_PROPS + ("Velocity", "IsAtTarget"):
        try:
            out[n] = _val(getattr(ag, n))
        except Exception:
            pass
    try:
        out["path_corners"] = [[_r(v.X), _r(v.Y)] for v in ag.PathCorners]
    except Exception:
        pass
    return out


def _mesh_summary(u, limit=0):
    d = vc.vcNavMeshData(u)
    polys = list(d.MeshVertices)
    out = {"polygons": len(polys), "restricted_polygons": len(list(d.RestrictedPolys)),
           "area_boundaries": len(list(d.AreaBoundaries))}
    xs = [v.X for poly in polys for v in poly]
    ys = [v.Y for poly in polys for v in poly]
    if xs:
        out["bounds"] = {"x": [_r(min(xs)), _r(max(xs))], "y": [_r(min(ys)), _r(max(ys))]}
    if limit > 0:
        out["polygon_vertices"] = [[[_r(v.X), _r(v.Y)] for v in poly] for poly in polys[:limit]]
    return out


_NAV_CTRL_PROPS = ("VisualizeMesh", "MeshType", "Connect All Pathways", "Connect All Transport Controllers", "Replace Others")


def navigation(a):
    """Navigation (Beta) of Process Modeling: controllers, mesh, obstacles, agents."""
    action = (a.get("action") or "status").lower()
    if action == "status":
        b = _nav_world_behavior()
        ctrls = []
        for c in _nav_controllers():
            u = b.findNavUnit(c.Name) if b is not None else None
            info = {"component": c.Name,
                    "settings": {p.Name: _val(p.Value) for p in c.Properties if p.Name in _NAV_CTRL_PROPS},
                    "pathways": _connected(c, "Pathways"),
                    "transport_controllers": _connected(c, "TransportControllers"),
                    "mesh_built": u is not None}
            if u is not None:
                info["agents"] = len(u.Agents)
                try:
                    info["mesh"] = _mesh_summary(u)
                except Exception as e:
                    info["mesh_error"] = str(e)
            ctrls.append(info)
        flagged, total = [], 0
        for c in _world().Components:
            p = _find_prop(c, "IsObstacle")
            if p is not None:
                total += 1
                if p.Value:
                    flagged.append(c.Name)
        out = {"controllers": ctrls, "obstacles": flagged, "components_with_obstacle_flag": total}
        if not ctrls:
            out["note"] = ("No navigation controller in the layout. Add 'Navigation Controller (Beta)' from the eCatalog "
                           "(Models by Type > Navigation (Beta)); it connects all pathways and transport controllers by default.")
        return out
    if action in ("generate", "clear"):
        c = _nav_controller(a)
        _press(c, "Generate Mesh" if action == "generate" else "Clear Mesh")
        b = _nav_world_behavior()
        u = b.findNavUnit(c.Name) if b is not None else None
        out = {"controller": c.Name, "action": action, "mesh_built": u is not None}
        if u is not None:
            try:
                out["mesh"] = _mesh_summary(u)
            except Exception as e:
                out["mesh_error"] = str(e)
        msgs = []
        try:
            msgs = [m.Text for m in list(_app().MessageService.Messages)[-5:] if "mesh" in m.Text.lower()]
        except Exception:
            pass
        if msgs:
            out["messages"] = msgs
        return out
    if action == "obstacles":
        names = a.get("components") or []
        if isinstance(names, str):
            names = [names]
        value = bool(a.get("value", True))
        done, missing = [], []
        for n in names:
            c = _comp(n)
            p = _find_prop(c, "IsObstacle")
            if p is None:
                missing.append(c.Name)
                continue
            p.Value = value
            done.append(c.Name)
        _world().LayoutModified = True
        out = {"set": done, "value": value, "note": "Rebuild the mesh (action=generate) so that the change takes effect."}
        if missing:
            out["no_property"] = missing
            out["note"] = ("These components have no IsObstacle property yet. The navigation controller adds it to all "
                           "components when it builds the first mesh (action=generate).")
        return out
    if action == "mesh":
        c, b, u = _nav_unit(a)
        out = {"controller": c.Name, "agents": len(u.Agents)}
        out.update(_mesh_summary(u, int(a.get("max_polygons") or 0)))
        return out
    if action == "agents":
        c, b, u = _nav_unit(a)
        return {"controller": c.Name, "agents": [_agent_info(ag) for ag in u.Agents],
                "note": "Agents exist while the simulation runs; the transport controllers create them for their resources."}
    if action in ("agent", "steer"):
        c, b, u = _nav_unit(a)
        comp = _comp(_need(a, "component"))
        ag = u.createAgent(comp)
        if action == "agent":
            for k, v in (a.get("settings") or {}).items():
                if k not in _AGENT_PROPS:
                    raise ValueError("Unknown agent setting '%s'. Allowed: %s" % (k, ", ".join(_AGENT_PROPS)))
                setattr(ag, k, float(v))
            return {"component": comp.Name, "agent": _agent_info(ag)}
        to = _need(a, "to")
        pos = _vector([to[0], to[1], to[2] if len(to) > 2 else comp.WorldPositionMatrix.P.Z])
        heading = a.get("heading")
        kw = {} if heading is None else {"heading": float(heading)}
        ok = ag.manualSteerTo(pos, **kw) if a.get("manual") else ag.autoSteerTo(pos, **kw)
        return {"component": comp.Name, "started": bool(ok), "agent": _agent_info(ag),
                "note": "The agent moves only while the simulation runs; a transport controller may give it new targets."}
    raise ValueError("Unknown action. Allowed: status, generate, clear, obstacles, mesh, agents, agent, steer")

# ---------------------------------------------------------------- Via solver through VC's API entry point

def _motion_index_before(stmts, i):
    for k in range(i - 1, -1, -1):
        if "Motion" in type(stmts[k]).__name__:
            return k
    return None


def _statement_joints(s, joint_count):
    pos = list(s.Positions)
    if not pos:
        raise ValueError("Statement has no position.")
    j = [float(x) for x in pos[0].JointValues]
    if len(j) < joint_count:
        raise ValueError("Statement '%s' has %d joint values, the robot has %d joints." % (pos[0].Name, len(j), joint_count))
    return j[:joint_count]


def via_solve_api(a):
    """Runs VC's via solver through its API action item (ViaSolverApiActionItem, which checks the licence itself)
    and inserts the intermediate motions of the solution in front of the goal statement."""
    import json
    import vcExecutor as vx
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("'%s' has no Executor." % c.Name)
    r = _routine(ex, a.get("routine"))
    scope = _scope(r, a.get("path"))
    stmts = list(scope.Statements)
    i = int(_need(a, "index"))
    if i < 0 or i >= len(stmts):
        raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
    goal = stmts[i]
    if "Motion" not in type(goal).__name__:
        raise ValueError("Statement %d is a %s; the via solver needs a motion statement as goal." % (i, type(goal).__name__))
    k = _motion_index_before(stmts, i)
    if k is None:
        raise ValueError("There is no motion statement before the goal: the via path is planned from the previous motion.")
    if "Linear" not in type(goal).__name__:
        # the API entry point checks the move to the goal as a linear motion; for a joint motion its answer is not valid
        return {"use_command": True, "goal_type": type(goal).__name__}
    n = len(list(ctrl.Joints))
    start_j = _statement_joints(stmts[k], n)
    goal_j = _statement_joints(goal, n)
    base = goal.Base.Name if goal.Base is not None else ""
    tool = goal.Tool.Name if goal.Tool is not None else ""
    inp = {"RobotName": c.Name, "BaseName": base, "ToolName": tool,
           "StartJointValues": start_j, "GoalJointValues": goal_j,
           "pythonCmdName": a.get("command") or "VcMcpViaResult", "outputPropertyName": "Result"}
    ret = _app().executeActionItem("ViaSolverApiActionItem", json.dumps(inp))
    return {"input": inp, "returned": [str(x) for x in (ret or ())], "start_index": k, "goal_index": i}


def via_insert_path(a):
    """Inserts the intermediate states of a via solver result (list of joint value lists with motion types)
    in front of the goal statement. The robot is moved to each state and the statement reads the pose in."""
    import vcExecutor as vx
    c, ctrl, ex = _robot(a.get("component"))
    r = _routine(ex, a.get("routine"))
    scope = _scope(r, a.get("path"))
    i = int(_need(a, "index"))
    goal = list(scope.Statements)[i]
    joints = list(ctrl.Joints)
    saved = [j.CurrentValue for j in joints]
    added = []
    try:
        for n, st in enumerate(a.get("states") or []):
            vals = st.get("joints") or []
            for j, v in zip(joints, vals):
                j.CurrentValue = float(v)
            linear = bool(st.get("linear"))
            t = vx.vcStatementType.LINEAR_MOTION if linear else vx.vcStatementType.JOINT_MOTION
            s = scope.createStatement(t, i + n)
            if goal.Base is not None:
                s.Base = goal.Base
            if goal.Tool is not None:
                s.Tool = goal.Tool
            s.readIn()
            try:
                list(s.Positions)[0].Name = "Via%d" % (n + 1)
            except Exception:
                pass
            added.append({"index": i + n, "type": "LINEAR_MOTION" if linear else "JOINT_MOTION",
                          "joints": [_r(float(v)) for v in vals]})
    finally:
        for j, v in zip(joints, saved):
            j.CurrentValue = v
    c.World.LayoutModified = True
    return {"inserted": added, "goal_index_now": i + len(added)}


# ---------------------------------------------------------------- Own path planner and path check (joint space)
#
# Collision checks use the layout's active collision detectors. A joint motion (PTP) of a VC robot is synchronous,
# so its path in joint space is a straight line; linear motions are sampled with VC's own motion interpolator.

import math
import time

def _active_detectors(names=None):
    dets = [it for it in _world().LayoutItems if type(it).__name__ == "vcCollisionDetector"]
    if names:
        want = set(n.lower() for n in names)
        dets = [d for d in dets if d.Name.lower() in want]
    else:
        dets = [d for d in dets if getattr(d, "Active", True) and getattr(d, "Enabled", True)]
    if not dets:
        raise ValueError("No active collision detector. Create one with vc_collision_detector "
                         "(a: the robot and its tool, b: the obstacles).")
    return dets


class _Checker(object):
    def __init__(self, ctrl, dets, clearance, step_deg):
        self.J = list(ctrl.Joints)
        self.n = len(self.J)
        self.lo, self.hi = _static_limits(self.J)     # envelope (coupled limits); in_limits checks exactly
        self.dets = dets
        self.tol = float(clearance or 0)
        self.step = max(0.1, float(step_deg or 1.0))
        self.M = vc.vcCollisionTestMethod.FIRST_COLLISION
        self.tests = 0

    def set(self, q):
        for j, v in zip(self.J, q):
            j.CurrentValue = v

    def hit(self, q):
        """Collision records at joint values q, or None."""
        self.set(q)
        self.tests += 1
        for d in self.dets:
            r = d.testCollisions(self.M, tolerance=self.tol) if self.tol > 0 else d.testCollisions(self.M)
            if r:
                return list(r)
        return None

    def in_limits(self, q):
        lo, hi = _joint_limits(self.J, q)
        return all(l - 1e-6 <= v <= h + 1e-6 for v, l, h in zip(q, lo, hi))

    def edge_free(self, a, b):
        """Straight line in joint space (= a joint motion) sampled at step_deg, midpoints first so that blocked
        edges fail early."""
        d = max(abs(y - x) for x, y in zip(a, b))
        n = max(1, int(math.ceil(d / self.step)))
        order, intervals = [], [(0, n)]
        while intervals:
            nxt = []
            for lo, hi in intervals:
                if hi - lo > 1:
                    m = (lo + hi) // 2
                    order.append(m)
                    nxt += [(lo, m), (m, hi)]
            intervals = nxt
        for k in order + [n]:
            f = k / float(n)
            if self.hit([x + (y - x) * f for x, y in zip(a, b)]):
                return False
        return True


def _dist(a, b):
    return max(abs(y - x) for x, y in zip(a, b))


def _toward(a, b, step):
    d = _dist(a, b)
    if d <= step:
        return list(b), True
    f = step / d
    return [x + (y - x) * f for x, y in zip(a, b)], False


def _single_via(chk, qs, qg, deadline):
    """Quick try before the search: one via point near the middle of start and goal, shifted along single joints
    and along A2/A3 together (lifting or lowering the arm), smallest shifts first. Solves most simple obstacles."""
    mid = [(x + y) / 2.0 for x, y in zip(qs, qg)]
    cands = []
    for d in (15, 30, 45, 60, 90, 120):
        for j in range(min(chk.n, 6)):
            for sgn in (1, -1):
                q = list(mid)
                q[j] += sgn * d
                cands.append(q)
        if chk.n >= 3:
            for s2, s3 in ((-1, -1), (-1, 1), (1, -1), (1, 1)):
                q = list(mid)
                q[1] += s2 * d
                q[2] += s3 * d
                cands.append(q)
    for q in cands:
        if time.time() > deadline:
            return None
        if chk.in_limits(q) and not chk.hit(q) and chk.edge_free(qs, q) and chk.edge_free(q, qg):
            return [list(qs), q, list(qg)]
    return None


def _rrt_connect(chk, qs, qg, deadline, rnd, ext=12.0):
    """RRT-Connect in joint space. Returns a list of joint vectors from qs to qg or None."""
    if chk.edge_free(qs, qg):
        return [qs, qg]
    quick = _single_via(chk, qs, qg, min(deadline, time.time() + 3.0))
    if quick:
        return quick
    # sample mostly in the region around start and goal (wide margin), sometimes in the full joint range
    lo_loc = [max(l, min(x, y) - 90.0) for x, y, l in zip(qs, qg, chk.lo)]
    hi_loc = [min(h, max(x, y) + 90.0) for x, y, h in zip(qs, qg, chk.hi)]
    ta, tb = [(list(qs), -1)], [(list(qg), -1)]
    a_is_start = True

    def nearest(tree, q):
        best, bi = None, 0
        for i, (p, _) in enumerate(tree):
            d = _dist(p, q)
            if best is None or d < best:
                best, bi = d, i
        return bi

    def extend(tree, q):
        i = nearest(tree, q)
        new, reached = _toward(tree[i][0], q, ext)
        if not chk.in_limits(new) or chk.hit(new) or not chk.edge_free(tree[i][0], new):
            return None, False
        tree.append((new, i))
        return len(tree) - 1, reached

    def branch(tree, i):
        out = []
        while i >= 0:
            out.append(tree[i][0])
            i = tree[i][1]
        return out

    while time.time() < deadline:
        u = rnd.random()
        if u < 0.1:
            target = list(qg if a_is_start else qs)
        elif u < 0.75:
            target = [rnd.uniform(l, h) for l, h in zip(lo_loc, hi_loc)]
        else:
            target = [rnd.uniform(l, h) for l, h in zip(chk.lo, chk.hi)]
        ia, _ = extend(ta, target)
        if ia is not None:
            qn = ta[ia][0]
            while time.time() < deadline:            # connect: grow the other tree toward the new node
                ib, reached = extend(tb, qn)
                if ib is None:
                    break
                if reached:
                    pa, pb = branch(ta, ia), branch(tb, ib)
                    path = list(reversed(pa)) + pb[1:]
                    return path if a_is_start else list(reversed(path))
        ta, tb = tb, ta
        a_is_start = not a_is_start
    return None


def _shortcut(chk, path, deadline, rnd, rounds=150):
    path = [list(p) for p in path]
    for _ in range(rounds):
        if len(path) <= 2 or time.time() > deadline:
            break
        i = rnd.randrange(0, len(path) - 2)
        j = rnd.randrange(i + 2, len(path))
        if chk.edge_free(path[i], path[j]):
            path = path[:i + 1] + path[j:]
    # greedy pass: from each point jump to the farthest reachable one
    out, i = [path[0]], 0
    while i < len(path) - 1:
        j = len(path) - 1
        while j > i + 1 and not chk.edge_free(path[i], path[j]):
            j -= 1
        out.append(path[j])
        i = j
    # pull each via point toward the middle of its neighbours while the path stays free: shorter, calmer motions
    for _ in range(25):
        if time.time() > deadline:
            break
        moved = False
        for k in range(1, len(out) - 1):
            mid = [(x + y) / 2.0 for x, y in zip(out[k - 1], out[k + 1])]
            for f in (0.5, 0.25, 0.1):
                q = [v + (m - v) * f for v, m in zip(out[k], mid)]
                if _dist(q, out[k]) < 0.2:
                    break
                if chk.in_limits(q) and not chk.hit(q) and chk.edge_free(out[k - 1], q) and chk.edge_free(q, out[k + 1]):
                    out[k] = q
                    moved = True
                    break
        if not moved:
            break
    return out


_INTERPOLATORS = {}


def _reset_interpolators():
    """Starts a new interpolator cache. Called at the start and end of every tool call that uses interpolators:
    an interpolator must never outlive its call, because the robot it belongs to may be deleted afterwards (e.g. by
    a new layout) and touching it then crashes VC's Python."""
    _INTERPOLATORS.clear()


def _interpolator(ctrl, stmt):
    """VC's motion interpolator for the move from the robot's current joint values to the target of stmt.
    One interpolator per robot and tool call is created and reused: VC keeps every interpolator it creates and
    updates all of them on each joint change, so creating one per check makes moving the robot slower and slower."""
    key = (ctrl.Component.Name, ctrl.Name)
    entry = _INTERPOLATORS.get(key)
    for attempt in (0, 1):
        if entry is None:
            ip = ctrl.createMotionInterpolator()
            entry = (ip, ip.createTarget(), ip.createTarget())
            _INTERPOLATORS[key] = entry
        ip, t0, t1 = entry
        try:
            t0.JointValues = [j.CurrentValue for j in ctrl.Joints]
            stmt.writeToTarget(t1)
            ip.Targets = [t0, t1]
            return ip
        except Exception:
            if attempt:
                raise
            entry = None            # e.g. the robot was replaced: create a new one


def _motion_samples(ctrl, chk, q_start, stmt):
    """Joint values along a motion statement, as VC interpolates it, starting at q_start.
    Returns (duration_s, [(time, joints)]) or raises if VC cannot interpolate the motion."""
    chk.set(q_start)
    ip = _interpolator(ctrl, stmt)
    T = float(ip.getCycleTimeAtTarget(1))
    if T <= 0:
        return 0.0, [(0.0, list(q_start))]
    coarse = [list(ip.interpolate(T * k / 20.0).JointValues) for k in range(21)]
    travel = sum(_dist(coarse[k], coarse[k + 1]) for k in range(20))
    n = max(2, int(math.ceil(travel / chk.step)))
    return T, [(T * k / float(n), list(ip.interpolate(T * k / float(n)).JointValues)) for k in range(n + 1)]


def _hit_info(recs):
    out = []
    for x in recs[:3]:
        try:
            a, b = x.NodeA, x.NodeB
            out.append("%s/%s <-> %s/%s" % (a.Component.Name, a.Name, b.Component.Name, b.Name))
        except Exception:
            out.append(str(x))
    return out


def _check_motion(ctrl, chk, q_start, stmt):
    try:
        T, samples = _motion_samples(ctrl, chk, q_start, stmt)
    except Exception as e:
        return {"error": "VC cannot interpolate this motion: %s" % e}, list(q_start)
    for t, q in samples:
        recs = chk.hit(q)
        if recs:
            return {"duration_s": _r(T), "collision": {"time_s": _r(t), "fraction": _r(t / T if T else 0),
                                                       "joints": [_r(v) for v in q], "with": _hit_info(recs)}}, samples[-1][1]
    return {"duration_s": _r(T), "samples": len(samples)}, samples[-1][1]


def _short_type(s):
    return type(s).__name__.replace("vc", "").replace("Statement", "")


def _first_pose(s, n):
    return [float(v) for v in list(s.Positions)[0].JointValues][:n]


def _walk_program(cont, q, label, visit, depth=0, where=None):
    """Goes through the statements of a container (routine or block scope) in program order: motions, called
    routines (followed up to 6 levels) and blocks. Every branch of a block (If/Else, While, Switch ...) starts from
    the same pose; after the block the program continues from the end of the first branch.
    visit(kind, statement, label, q) returns the pose afterwards. 'where' (dict) receives label -> (container, index)."""
    for i, s in enumerate(list(cont.Statements)):
        lab = "%s/%d" % (label, i)
        if where is not None:
            where[lab] = (cont, i)
        tn = type(s).__name__
        if "Motion" in tn:
            q = visit("motion", s, lab, q)
            continue
        routine = None
        if "Call" in tn:
            p = _find_prop(s, "Routine")      # a property of the statement, not an attribute
            routine = p.Value if p is not None else None
        if routine is not None and depth < 6:
            visit("call", s, lab, q)
            q = _walk_program(routine, q, "%s>%s" % (lab, routine.Name or "Main"), visit, depth + 1, where)
            continue
        visit("other", s, lab, q)
        try:
            scopes = list(s.Scopes)
        except Exception:
            scopes = []
        if scopes and depth < 12:
            q_end = None
            for j, sc in enumerate(scopes):
                qj = _walk_program(sc, q, "%s:%s[%d]" % (lab, _short_type(s), j), visit, depth + 1, where)
                if j == 0:
                    q_end = qj
            if q_end is not None:
                q = q_end
    return q

def _attached_components(robot):
    """Components attached somewhere below the robot (gripper, tool, held parts)."""
    out = []
    for c in _world().Components:
        if c.Name == robot.Name:
            continue
        p = c.Parent
        guard = 0
        while p is not None and guard < 20:
            guard += 1
            owner = getattr(p, "Component", None)
            if owner is None:
                break
            if owner.Name == robot.Name:
                out.append(c)
                break
            if owner.Name == c.Name:
                p = owner.Parent
                continue
            p = owner.Parent
    return out


def _coverage_warnings(robot, dets):
    """Warns about components attached to the robot that none of the detectors includes."""
    attached = _attached_components(robot)
    if not attached:
        return []
    covered = set()
    tree_roots = set()
    for d in dets:
        for lst in (d.NodeListA, d.NodeListB):
            for e in lst:
                node = e.Node
                if node is None:
                    continue
                name = getattr(node, "Name", "")
                comp = getattr(node, "Component", None)
                covered.add(name)
                if comp is not None:
                    covered.add(comp.Name)
                if "TREE" in str(e.Scope):
                    tree_roots.add(comp.Name if comp is not None else name)
    missing = [c.Name for c in attached if c.Name not in covered and robot.Name not in tree_roots]
    if not missing:
        return []
    return ["%s carries %s, but no collision detector includes %s. Its collisions are not checked. Create the detector "
            "with vc_collision_detector include_attached=true (robot with everything attached to it)."
            % (robot.Name, ", ".join(missing), "it" if len(missing) == 1 else "them")]


def path_check(a):
    _reset_interpolators()
    try:
        return _path_check_impl(a)
    finally:
        _reset_interpolators()


def _path_check_impl(a):
    """Moves the robot through its program as VC interpolates the motions and reports collisions. Follows called
    routines and blocks unless from_index/to_index restrict the check to top-level statements of one routine."""
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("'%s' has no Executor." % c.Name)
    r = _routine(ex, a.get("routine"))
    stmts = list(_scope(r, a.get("path")).Statements)
    dets = _active_detectors(a.get("detectors"))
    chk = _Checker(ctrl, dets, a.get("clearance_mm"), a.get("step_deg"))
    saved = [j.CurrentValue for j in chk.J]
    out = []
    state = {"free": True}
    top_level = a.get("from_index") is not None or a.get("to_index") is not None
    first = int(a.get("from_index") or 0)
    last = int(a["to_index"]) if a.get("to_index") is not None else len(stmts) - 1

    def visit(kind, s, lab, q):
        if kind != "motion":
            return q
        entry = {"at": lab, "type": _short_type(s), "name": list(s.Positions)[0].Name}
        if top_level:
            entry["index"] = int(lab.split("/")[-1])
        if q is None:
            q = _first_pose(s, chk.n)
            entry["note"] = "start pose"
            recs = chk.hit(q)
            if recs:
                entry["collision"] = {"time_s": 0, "joints": [_r(v) for v in q], "with": _hit_info(recs)}
                state["free"] = False
            out.append(entry)
            return q
        res, q2 = _check_motion(ctrl, chk, q, s)
        entry.update(res)
        if "collision" in entry or "error" in entry:
            state["free"] = False
        out.append(entry)
        return q2

    try:
        if top_level:
            q = None
            for i, s in enumerate(stmts):
                if "Motion" in type(s).__name__ and first <= i <= last:
                    q = visit("motion", s, "%s/%d" % (r.Name or "Main", i), q)
        else:
            _walk_program(_scope(r, a.get("path")), None, r.Name or "Main", visit)
    finally:
        chk.set(saved)
        _app().render()
    res = {"component": c.Name, "collision_free": state["free"], "motions": out, "collision_tests": chk.tests,
           "clearance_mm": chk.tol, "step_deg": chk.step,
           "note": "'at' is routine/index, with '>' for called routines and ':Type[n]' for branch n of a block. Every branch "
                   "starts from the pose before the block. Blending (accuracy zones) is not taken into account; "
                   "vc_simulation_run with detect_collisions checks the real run."}
    warnings = _coverage_warnings(c, dets)
    if warnings:
        res["warnings"] = warnings
    return res


def _motion_time(ctrl, chk, q_start, stmt):
    chk.set(q_start)
    ip = _interpolator(ctrl, stmt)
    T = float(ip.getCycleTimeAtTarget(1))
    return T, (list(ip.interpolate(T).JointValues) if T > 0 else list(q_start))


def cycle_time(a):
    _reset_interpolators()
    try:
        return _cycle_time_impl(a)
    finally:
        _reset_interpolators()


def _cycle_time_impl(a):
    """Cycle time of a robot program without simulation: the duration of every motion from VC's motion interpolator
    plus delay statements; called routines and the first branch of blocks are followed."""
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("'%s' has no Executor." % c.Name)
    r = _routine(ex, a.get("routine"))
    stmts = list(_scope(r, a.get("path")).Statements)
    chk = _Checker(ctrl, [], 0, 1)
    saved = [j.CurrentValue for j in chk.J]
    rows, per_routine, waits = [], {}, []
    totals = {"motion": 0.0, "delay": 0.0}

    def add(lab, kind, name, t):
        rows.append({"at": lab, "type": kind, "name": name, "time_s": _r(t)})
        routine = lab.split(">")[-1].split("/")[0] if ">" in lab else (r.Name or "Main")
        per_routine[routine] = per_routine.get(routine, 0.0) + t

    def visit(kind, s, lab, q):
        if ":" in lab and not lab.split(":")[-1].split("/")[0].endswith("[0]"):
            branch_first = False
        else:
            branch_first = True
        if kind == "motion":
            if q is None:
                return _first_pose(s, chk.n)
            try:
                T, q2 = _motion_time(ctrl, chk, q, s)
            except Exception as e:
                rows.append({"at": lab, "type": _short_type(s), "error": str(e)})
                return q
            if branch_first:
                totals["motion"] += T
                add(lab, _short_type(s), list(s.Positions)[0].Name, T)
            return q2
        tn = type(s).__name__
        if "Delay" in tn:
            p = _find_prop(s, "Delay")
            try:
                t = float(p.Value) if p is not None else 0.0
            except Exception:
                t = 0.0
            if branch_first:
                totals["delay"] += t
                add(lab, "Delay", "", t)
        elif any(k in tn for k in ("Wait", "Sync", "Signal")) and "Set" not in tn:
            waits.append({"at": lab, "type": _short_type(s)})
        return q

    try:
        _walk_program(_scope(r, a.get("path")), None, r.Name or "Main", visit)
    finally:
        chk.set(saved)
        _app().render()
    top = sorted([x for x in rows if "time_s" in x], key=lambda x: -x["time_s"])[:int(a.get("top") or 10)]
    total = totals["motion"] + totals["delay"]
    res = {"component": c.Name, "routine": r.Name or "Main", "cycle_time_s": _r(total),
           "motion_time_s": _r(totals["motion"]), "delay_time_s": _r(totals["delay"]),
           "per_routine_s": {k: _r(v) for k, v in per_routine.items()},
           "largest": [dict(x, share_percent=_r(100.0 * x["time_s"] / total) if total else 0) for x in top],
           "note": "Estimate: every motion from standstill to standstill as VC interpolates it (speed, acceleration, "
                   "joint limits); blending zones would make the real run shorter. Waits for signals and other "
                   "robots are not counted. vc_simulation_run gives the real time."}
    if waits:
        res["waits_not_counted"] = waits
    if a.get("all_statements"):
        res["statements"] = rows
    return res


def _insert_vias(ctrl, chk, cont, i, goal, vias):
    """Inserts joint motions Via1, Via2 ... at index i of the container (in front of the goal): the robot is moved
    to each pose and the new statement reads it in with the goal's base and tool."""
    import vcExecutor as vx
    added = []
    for n, q in enumerate(vias):
        chk.set(q)
        s = cont.createStatement(vx.vcStatementType.JOINT_MOTION, i + n)
        if goal.Base is not None:
            s.Base = goal.Base
        if goal.Tool is not None:
            s.Tool = goal.Tool
        s.readIn()
        try:
            list(s.Positions)[0].Name = "Via%d" % (n + 1)
        except Exception:
            pass
        added.append({"index": i + n, "type": "JOINT_MOTION", "joints": [_r(v) for v in q]})
    return added


def _plan_motion(c, ctrl, chk, cont, i, qs, a, deadline, rnd):
    """Plans and inserts via points for the motion at index i of the container, starting from joint values qs."""
    t0 = time.time()
    goal = list(cont.Statements)[i]
    linear = "Linear" in type(goal).__name__
    try:
        T, samples = _motion_samples(ctrl, chk, qs, goal)
    except Exception as e:
        return {"solved": False, "reason": "VC cannot interpolate the goal motion: %s" % e}
    qg = samples[-1][1]
    for name, q in (("start", qs), ("goal", qg)):
        recs = chk.hit(q)
        if recs:
            return {"solved": False, "reason": "The %s pose itself collides: %s" % (name, ", ".join(_hit_info(recs)))}
    res, _ = _check_motion(ctrl, chk, qs, goal)
    if "collision" not in res and "error" not in res:
        return {"solved": True, "via_points": 0, "note": "The motion is already collision-free; nothing was inserted."}

    def linear_free(q):
        r2, _ = _check_motion(ctrl, chk, q, goal)
        return "collision" not in r2 and "error" not in r2

    path = None
    if not linear:
        path = _rrt_connect(chk, qs, qg, deadline, rnd)
        if path:
            path = _shortcut(chk, path, deadline, rnd)
    else:
        # the last segment is the linear goal motion: find a free approach pose from which it is collision-free
        cands = []
        for scale in (5, 10, 20, 35, 50):
            for _ in range(12):
                q = [v + rnd.uniform(-scale, scale) for v in qg]
                if chk.in_limits(q) and not chk.hit(q):
                    cands.append(q)
        cands.sort(key=lambda q: _dist(q, qg))
        for qa in cands:
            if time.time() > deadline:
                break
            if not linear_free(qa):
                continue
            p = _rrt_connect(chk, qs, qa, deadline, rnd)
            if p:
                path = _shortcut(chk, p, deadline, rnd) + [qg]
                break
    if not path:
        return {"solved": False, "reason": "No collision-free path found within the time limit. Try a longer max_time_s, "
                "a smaller clearance, another seed, or check that start and goal are reachable."}
    vias = path[1:-1]
    inserted = _insert_vias(ctrl, chk, cont, i, goal, vias)
    # verify the inserted motions and the goal with VC's interpolator
    q = qs
    verification, ok = [], True
    for s in list(cont.Statements)[i:i + len(vias) + 1]:
        r2, q = _check_motion(ctrl, chk, q, s)
        r2["name"] = list(s.Positions)[0].Name
        if "collision" in r2 or "error" in r2:
            ok = False
        verification.append(r2)
    return {"solved": True, "via_points": len(vias), "inserted": inserted, "verified_collision_free": ok,
            "verification": verification, "planning_time_s": _r(time.time() - t0)}


def _planner_setup(a):
    import random
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("'%s' has no Executor." % c.Name)
    chk = _Checker(ctrl, _active_detectors(a.get("detectors")), a.get("clearance_mm"), a.get("step_deg"))
    return c, ctrl, ex, chk, random.Random(int(a.get("seed") or 1))


def plan_via_path(a):
    _reset_interpolators()
    try:
        return _plan_via_path_impl(a)
    finally:
        _reset_interpolators()


def _plan_via_path_impl(a):
    """Own via solver: plans a collision-free joint-space path from the motion before the goal to the goal
    statement and inserts the intermediate points as joint motions."""
    c, ctrl, ex, chk, rnd = _planner_setup(a)
    r = _routine(ex, a.get("routine"))
    scope = _scope(r, a.get("path"))
    stmts = list(scope.Statements)
    i = int(_need(a, "index"))
    if i < 0 or i >= len(stmts) or "Motion" not in type(stmts[i]).__name__:
        raise ValueError("Statement %d is not a motion statement." % i)
    k = _motion_index_before(stmts, i)
    if k is None:
        raise ValueError("There is no motion statement before the goal in this routine or block. Use all=true: it follows "
                         "the program and knows the pose the robot comes from (e.g. the caller of a subroutine).")
    saved = [j.CurrentValue for j in chk.J]
    try:
        qs = _first_pose(stmts[k], chk.n)
        out = _plan_motion(c, ctrl, chk, scope, i, qs, a, time.time() + float(a.get("max_time_s") or 20), rnd)
    finally:
        chk.set(saved)
        _app().render()
    out["collision_tests"] = chk.tests
    out["clearance_mm"] = chk.tol
    warnings = _coverage_warnings(c, chk.dets)
    if warnings:
        out["warnings"] = warnings
    return out


def plan_via_path_all(a):
    _reset_interpolators()
    try:
        return _plan_via_path_all_impl(a)
    finally:
        _reset_interpolators()


def _plan_via_path_all_impl(a):
    """Solves every colliding motion of the program: follows the program from the routine (default Main) through
    called routines and blocks, collects the colliding motions with the pose the robot comes from, and plans them
    from the last to the first (inserting in front of a later motion does not move the earlier ones). A motion in a
    routine that is called several times is solved once, from its first call."""
    import re
    c, ctrl, ex, chk, rnd = _planner_setup(a)
    r = _routine(ex, a.get("routine"))
    saved = [j.CurrentValue for j in chk.J]
    where, todo, seen, start_bad = {}, [], set(), []
    removed = []
    if a.get("replace_vias"):
        # remove the via points of an earlier planning (joint motions named Via1, Via2 ...) and plan again
        found = {}
        _walk_program(_scope(r, a.get("path")), None, r.Name or "Main", lambda k, s, lab, q: q, where=found)
        for lab in sorted(found, key=lambda x: -found[x][1]):
            cont, idx = found[lab]
            stmts = list(cont.Statements)
            if idx < len(stmts) and "JointMotion" in type(stmts[idx]).__name__:
                name = list(stmts[idx].Positions)[0].Name
                if re.match(r"^Via\d+$", name or ""):
                    stmts[idx].delete()
                    removed.append(lab.split(">")[-1])
        removed = sorted(set(removed))

    def visit(kind, s, lab, q):
        if kind != "motion":
            return q
        if q is None:
            q = _first_pose(s, chk.n)
            recs = chk.hit(q)
            if recs:
                start_bad.append({"at": lab, "with": _hit_info(recs)})
            return q
        res, q2 = _check_motion(ctrl, chk, q, s)
        key = lab.split(">")[-1]
        if ("collision" in res or "error" in res) and key not in seen:
            seen.add(key)
            todo.append((lab, q))
        return q2

    results = []
    try:
        _walk_program(_scope(r, a.get("path")), None, r.Name or "Main", visit, where=where)
        budget = float(a.get("max_time_s") or 20)
        for lab, qs in reversed(todo):
            cont, i = where[lab]
            res = _plan_motion(c, ctrl, chk, cont, i, qs, a, time.time() + budget, rnd)
            res["at"] = lab
            results.append(res)
    finally:
        chk.set(saved)
        _app().render()
    final = path_check({k: v for k, v in a.items() if k not in ("index", "all", "from_index", "to_index")})
    out = {"colliding_motions": len(todo), "solved": sum(1 for x in results if x.get("solved")),
           "results": list(reversed(results)), "collision_free_now": final["collision_free"],
           "still_colliding": [m for m in final["motions"] if "collision" in m or "error" in m],
           "collision_tests": chk.tests, "clearance_mm": chk.tol}
    if removed:
        out["removed_old_vias"] = len(removed)
    if start_bad:
        out["start_pose_collides"] = start_bad
    if any("pose itself collides" in (x.get("reason") or "") for x in results) and not a.get("replace_vias"):
        out["hint"] = ("A start or goal pose collides. If it is a via point of an earlier planning, replace_vias=true removes "
                       "the via points (Via1, Via2 ...) and plans again.")
    if final.get("warnings"):
        out["warnings"] = final["warnings"]
    return out


# ---------------------------------------------------------------- Robot placement

def _tcp_world(ctrl, stmt):
    """World pose of the tool centre point at the end of a motion statement (robot moved to its joint values)."""
    tool = stmt.Tool
    m = ctrl.FlangeNode.WorldPositionMatrix
    if tool is not None:
        m = m * tool.PositionMatrix
    return m, (tool.Name if tool is not None else "")


def robot_placement(a):
    """Searches a floor position (and rotation) for a robot from which all targets of its program are reachable
    (VC's inverse kinematics) and, with active collision detectors, collision-free at the targets."""
    import vcRobotics as vr
    c, ctrl, ex = _robot(a.get("component"))
    if ex is None:
        raise ValueError("'%s' has no Executor." % c.Name)
    r = _routine(ex, a.get("routine"))
    chk = _Checker(ctrl, [], 0, 1)
    dets = []
    if a.get("check_collisions", True):
        try:
            dets = _active_detectors(a.get("detectors"))
        except ValueError:
            dets = []
    chk.dets = dets
    saved_joints = [j.CurrentValue for j in chk.J]
    saved_pos = c.PositionMatrix
    # 1. targets as fixed world poses, taken at the current placement
    targets = []

    def visit(kind, s, lab, q):
        if kind == "motion":
            q = _first_pose(s, chk.n)
            chk.set(q)
            m, tool = _tcp_world(ctrl, s)
            targets.append({"at": lab, "name": list(s.Positions)[0].Name, "world": m, "tool": tool})
            return q
        return q

    try:
        _walk_program(_scope(r, a.get("path")), None, r.Name or "Main", visit)
        if not targets:
            raise ValueError("The program has no motion statements.")
        p0 = saved_pos.P
        w0 = saved_pos.WPR
        area = a.get("area") or {}
        span = float(a.get("search_radius_mm") or 500)
        xr = area.get("x") or [p0.X - span, p0.X + span]
        yr = area.get("y") or [p0.Y - span, p0.Y + span]
        step = max(10.0, float(a.get("step_mm") or 100))
        rots = a.get("rotations_deg") or [w0.Z]
        nx = int((xr[1] - xr[0]) / step) + 1
        ny = int((yr[1] - yr[0]) / step) + 1
        if nx * ny * len(rots) > 4000:
            raise ValueError("Too many candidates (%d); use a larger step_mm or a smaller area." % (nx * ny * len(rots)))

        def evaluate(x, y, rz):
            m = vc.vcMatrix.new()
            m.translateAbs(x, y, p0.Z)
            m.rotateRelZ(rz)
            c.PositionMatrix = m
            try:
                c.update()
            except Exception:
                pass
            # inverse of the new placement, built from the same values (WorldPositionMatrix is not updated at once)
            inv = vc.vcMatrix.new()
            inv.translateAbs(x, y, p0.Z)
            inv.rotateRelZ(rz)
            inv.invert()
            unreachable, colliding, margin = [], [], 1.0
            for t in targets:
                mt = ctrl.createTarget()
                mt.TargetMode = vr.vcMotionTargetMode.ROBOTROOT
                if t["tool"]:
                    mt.ToolName = t["tool"]
                mt.JointValues = saved_joints
                mt.Target = inv * t["world"]
                warnings = list(mt.getConfigWarnings())
                ok = [k for k, wv in enumerate(warnings) if int(wv) == 0]
                if not ok:
                    unreachable.append(t["name"])
                    continue
                best = None
                for cfg in ok:
                    mt.JointValues = saved_joints          # same seed for every configuration: deterministic turns
                    mt.RobotConfig = cfg
                    mt.Target = inv * t["world"]
                    jv = list(mt.JointValues)[:chk.n]
                    mg = min(min(v - l, h - v) / max(1e-6, h - l) for v, l, h in zip(jv, chk.lo, chk.hi))
                    if best is None or mg > best[0]:
                        best = (mg, jv)
                margin = min(margin, best[0])
                if dets and chk.hit(best[1]):
                    colliding.append(t["name"])
            reach = len(targets) - len(unreachable)
            dist = ((x - p0.X) ** 2 + (y - p0.Y) ** 2) ** 0.5
            score = reach * 1000 - len(colliding) * 500 + margin * 100 - dist * 0.01
            return {"x": _r(x), "y": _r(y), "rz": _r(rz), "reachable": reach, "unreachable": unreachable,
                    "colliding": colliding, "joint_margin": _r(margin), "distance_mm": _r(dist), "_score": score}

        current = evaluate(p0.X, p0.Y, w0.Z)
        results = []
        t0 = time.time()
        budget = float(a.get("max_time_s") or 60)
        for i in range(nx):
            for j in range(ny):
                for rz in rots:
                    if time.time() - t0 > budget:
                        break
                    results.append(evaluate(xr[0] + i * step, yr[0] + j * step, float(rz)))
        results.sort(key=lambda d: -d["_score"])
    finally:
        c.PositionMatrix = saved_pos
        chk.set(saved_joints)
        _app().render()
    for d in [current] + results:
        d.pop("_score", None)
    best = results[0] if results else None
    out = {"component": c.Name, "targets": len(targets), "candidates_tested": len(results),
           "current": current, "best": results[:int(a.get("top") or 5)],
           "collision_check": bool(dets),
           "note": "Targets are the TCP poses of the program at the current placement, kept fixed in the world. "
                   "joint_margin: smallest distance of any joint to its limit (share of its range) over all targets. "
                   "Move the robot with vc_set_transform (undoable) to apply a result."}
    if best and a.get("apply"):
        m = vc.vcMatrix.new()
        m.translateAbs(best["x"], best["y"], saved_pos.P.Z)
        m.rotateRelZ(best["rz"])
        c.PositionMatrix = m
        _world().LayoutModified = True
        out["applied"] = best
    return out

# ---------------------------------------------------------------- Process Modeling: assemblies, product filters, resources

def _pose_matrix(v):
    """[x, y, z] or [x, y, z, rx, ry, rz] (mm, degrees) -> vcMatrix."""
    v = list(v or [0, 0, 0]) + [0] * 6
    return _matrix({"x": v[0], "y": v[1], "z": v[2], "rx": v[3], "ry": v[4], "rz": v[5]})


def _pm():
    return _world().ProcessController


def _product_type(name):
    pt = _pm().ProductTypeManager.findProductType(name)
    if pt is None:
        raise ValueError("Product type not found: %s. Available: %s" % (
            name, [x.Name for x in _pm().ProductTypeManager.ProductTypes]))
    return pt


def _filter_info(f):
    if f is None:
        return None
    t = type(f).__name__
    d = {"type": t.replace("vc", "").replace("ProductFilter", "").replace("Filter", "") or t}
    try:
        if t == "vcProductTypeFilter":
            d["product_types"] = [x.Name for x in f.AcceptedProductTypes]
            d["flow_groups"] = [x.Name for x in f.AcceptedFlowGroups]
        elif t == "vcProductPropertyFilter":
            d["property"] = f.TargetProperty.Value
            d["operator"] = str(f.Operator).split(".")[-1]
            d["value"] = f.ComparisonValue.Value
        elif t == "vcExpressionProductFilter":
            d["expression"] = f.Expression.Value
        elif t == "vcCombinationProductFilter":
            d["parts"] = [dict(_filter_info(op.Filter) or {}, operation=str(op.Operation).split(".")[-1]) for op in f.Filters]
    except Exception as e:
        d["error"] = str(e)
    return d


def _configure_filter(f, spec):
    import vcProcessModel as pm
    t = type(f).__name__
    if t == "vcProductTypeFilter":
        if spec.get("product_types") is not None:
            f.AcceptedProductTypes = [_product_type(n) for n in spec["product_types"]]
        if spec.get("flow_groups") is not None:
            f.AcceptedFlowGroups = [_flow_group(n) for n in spec["flow_groups"]]
    elif t == "vcProductPropertyFilter":
        f.TargetProperty.Value = str(_need(spec, "property"))
        ops = {"=": "EQUAL", "==": "EQUAL", "!=": "NOT_EQUAL", "<>": "NOT_EQUAL", ">": "GREATER_THAN", ">=": "GREATER_OR_EQUAL",
               "<": "LESS_THAN", "<=": "LESS_OR_EQUAL"}
        op = str(spec.get("operator") or "=").strip()
        f.Operator = getattr(pm.vcBooleanComparisonOperator, ops.get(op, op.upper()))
        v = spec.get("value")
        f.ComparisonValue.Value = v if isinstance(v, str) else str(v)
    elif t == "vcExpressionProductFilter":
        f.Expression.Value = str(_need(spec, "expression"))
    elif t == "vcCombinationProductFilter":
        while len(list(f.Filters)) > 0:          # replace, do not append to an earlier combination
            f.removeFilter(0)
        for part in spec.get("parts") or []:
            ptype = _filter_type(part.get("type"))
            oper = getattr(pm.vcCombinationBooleanOperation, str(part.get("operation") or "and").upper())
            op = f.insertFilter(ptype, oper)
            _configure_filter(op.Filter, part)


def _filter_type(name):
    import vcProcessModel as pm
    key = (name or "product_type").lower().replace("-", "_")
    # product type filters are created as CONFIGURABLE_PRODUCT_TYPE: VC refuses PRODUCT_TYPE for statements and pattern items
    table = {"product_type": "CONFIGURABLE_PRODUCT_TYPE", "type": "CONFIGURABLE_PRODUCT_TYPE", "property": "PRODUCT_PROPERTY",
             "product_property": "PRODUCT_PROPERTY", "expression": "EXPRESSION", "accept_all": "ACCEPT_ALL",
             "all": "ACCEPT_ALL", "combination": "COMBINATION"}
    if key not in table:
        raise ValueError("Unknown filter type '%s'. Allowed: product_type, property, expression, accept_all, combination" % name)
    return getattr(pm.vcProductFilterType, table[key])


def assembly(a):
    """Assembly product types (built from several products), their steps and the assembly patterns that say which
    product type goes to which position."""
    import vcProcessModel as pm
    pc = _pm()
    action = (a.get("action") or "list").lower()
    ptm, apm = pc.ProductTypeManager, pc.AssemblyPatternManager

    def pattern_info(p):
        slots = []
        for s in p.Slots:
            it = s.Item
            slots.append({"id": s.UniqueId, "order": s.OrderIndex, "position": _pose(s.Position),
                          "default_product_type": it.DefaultProductType.Name if it.DefaultProductType is not None else None,
                          "filter": _filter_info(it.Filter)})
        return {"name": p.Name, "slots": slots}

    def step_info(st):
        return {"name": st.Name, "position": _pose(st.RelativeFrame),
                "pattern": st.Pattern.Name if st.Pattern is not None else None,
                "steps": [step_info(x) for x in st.ChildSteps]}

    def find_assembly():
        t = _product_type(_need(a, "assembly"))
        if type(t).__name__ != "vcAssemblyProductType":
            raise ValueError("'%s' is not an assembly product type." % t.Name)
        return t

    if action == "list":
        types = [t for t in ptm.ProductTypes if type(t).__name__ == "vcAssemblyProductType"]
        return {"assemblies": [{"name": t.Name, "root": step_info(t.RootStep)} for t in types],
                "patterns": [pattern_info(p) for p in apm.Patterns]}
    if action == "create_type":
        name = _need(a, "name")
        t = ptm.findProductType(name)
        if t is None:
            g = pc.FlowGroupManager.findGroup(a.get("flow_group") or name) or pc.FlowGroupManager.createGroup(a.get("flow_group") or name)
            t = ptm.createProductTypeTo(g, name, True)
        return {"assembly": t.Name, "root": step_info(t.RootStep)}
    if action == "create_pattern":
        name = _need(a, "name")
        p = apm.findPattern(name) or apm.createPattern(name)
        for spec in a.get("slots") or []:
            s = p.createSlot()
            s.Position = _pose_matrix(spec.get("position"))
            it = s.Item
            if spec.get("product_type"):
                it.DefaultProductType = _product_type(spec["product_type"])
            accept = spec.get("accept") or ([spec["product_type"]] if spec.get("product_type") else None)
            if accept:
                f = it.setFilter(pm.vcProductFilterType.CONFIGURABLE_PRODUCT_TYPE)    # PRODUCT_TYPE is refused for pattern items
                f.AcceptedProductTypes = [_product_type(n) for n in accept]
        return {"pattern": pattern_info(p)}
    if action == "add_step":
        t = find_assembly()
        parent = t.findStep(a["parent"]) if a.get("parent") else t.RootStep
        if parent is None:
            raise ValueError("Parent step not found: %s" % a.get("parent"))
        st = t.findStep(a["name"]) if a.get("name") else None
        if st is None:
            st = t.createStepTo(parent, a["name"], 1000000) if a.get("name") else t.createStepTo(parent, 1000000)
        if a.get("position") is not None:
            _find_prop(st, "RelativePosition").Value = _pose_matrix(a["position"])   # RelativeFrame cannot be set directly
        if a.get("pattern"):
            pat = apm.findPattern(a["pattern"])
            if pat is None:
                raise ValueError("Pattern not found: %s" % a["pattern"])
            st.Pattern = pat
        _world().LayoutModified = True
        return {"assembly": t.Name, "root": step_info(t.RootStep)}
    if action == "set_root_pattern":
        t = find_assembly()
        pat = apm.findPattern(_need(a, "pattern"))
        if pat is None:
            raise ValueError("Pattern not found: %s" % a["pattern"])
        t.RootStep.Pattern = pat
        return {"assembly": t.Name, "root": step_info(t.RootStep)}
    if action == "delete_step":
        t = find_assembly()
        st = t.findStep(_need(a, "name"))
        if st is None:
            raise ValueError("Step not found: %s" % a["name"])
        st.delete()
        return {"assembly": t.Name, "root": step_info(t.RootStep)}
    if action == "delete_pattern":
        p = apm.findPattern(_need(a, "name"))
        if p is None:
            raise ValueError("Pattern not found: %s" % a["name"])
        p.delete()
        return {"patterns": [x.Name for x in apm.Patterns]}
    raise ValueError("Unknown action. Allowed: list, create_type, create_pattern, add_step, set_root_pattern, delete_step, delete_pattern")


def product_filter(a):
    """Reads or sets the product filter of a process statement (Transport In, Get Products, Buffer, Select, Reserve,
    Detach ...): which products the statement accepts."""
    c = _comp(a.get("component"))
    ex = _executor(c)
    procs = list(ex.Processes)
    pname = a.get("process")
    p = procs[0] if (not pname and len(procs) == 1) else next((x for x in procs if x.Name == pname), None)
    if p is None:
        raise ValueError("Process not found: %s. Available: %s" % (pname, [x.Name for x in procs]))
    stmts = list(_scope(p, a.get("path")).Statements)
    i = int(_need(a, "index"))
    if i < 0 or i >= len(stmts):
        raise ValueError("Index out of range 0..%d" % (len(stmts) - 1))
    s = stmts[i]
    if not hasattr(s, "setFilter"):
        raise ValueError("Statement %d (%s) has no product filter." % (i, type(s).__name__))
    spec = a.get("filter")
    if spec:
        ftype = _filter_type(spec.get("type"))
        if "CONFIGURABLE_PRODUCT_TYPE" in str(ftype) and type(s.Filter).__name__ == "vcProductTypeFilter":
            f = s.Filter          # already a product type filter: change it in place
        else:
            f = s.setFilter(ftype)
        _configure_filter(f, spec)
        _world().LayoutModified = True
    return {"component": c.Name, "process": p.Name, "index": i, "statement": type(s).__name__[2:].replace("Statement", ""),
            "filter": _filter_info(s.Filter)}


_RESOURCE_MODELS = {
    "human": "Visual Components/Resources/Human (Otto).vcmx",
    "human_anna": "Visual Components/Resources/Human (Anna).vcmx",
    "mobile_robot": "Visual Components/Mobile Robots/Mobile Robot Resource.vcmx",
    "human_controller": "Visual Components/Transport Controllers/Human Transport Controller.vcmx",
    "mobile_robot_controller": "Visual Components/Transport Controllers/Mobile Robot Transport Controller.vcmx",
}


def _model_uri(spec):
    import os
    rel = _RESOURCE_MODELS.get(str(spec).lower(), spec)
    if os.path.isabs(rel):
        path = rel
    else:
        base = os.path.join(os.environ.get("PUBLIC", r"C:\Users\Public"), "Documents", "Visual Components", "5.1", "Models", "Components")
        path = os.path.join(base, rel.replace("/", os.sep))
    if not os.path.exists(path):
        raise ValueError("Model file not found: %s (give a full path or one of %s)" % (path, ", ".join(_RESOURCE_MODELS)))
    return "file:///" + path.replace("\\", "/")


def _is_transport_controller(c):
    for b in c.Behaviors:
        if "TRANSPORT_CONTROLLER" in str(b.Type).upper():
            return True
    return False


def pm_resources(a):
    """Resources of Process Modeling: transport controllers (human, mobile robot ...) and the resources connected to
    them. add creates resources from the eCatalog and connects them to a controller."""
    action = (a.get("action") or "list").lower()
    w = _world()

    def ctrl_info(c):
        ifs = {}
        for i in _interfaces(c):
            try:
                if isinstance(i, vb.vcOneToManyInterface):
                    ifs[i.Name] = [x.Name for x in i.ConnectedComponents]
                elif i.ConnectedComponent is not None:
                    ifs[i.Name] = [i.ConnectedComponent.Name]
            except Exception:
                pass
        return {"component": c.Name, "interfaces": ifs}

    if action == "list":
        return {"transport_controllers": [ctrl_info(c) for c in w.Components if _is_transport_controller(c)]}
    if action == "create_controller":
        node = _app().loadVCMX(_model_uri(a.get("model") or "human_controller"))
        comp = node.Component if hasattr(node, "Component") and node.Component is not None else node
        if a.get("name"):
            comp.Name = a["name"]
        if a.get("position") is not None:
            comp.PositionMatrix = _pose_matrix(a["position"])
        w.LayoutModified = True
        return {"created": ctrl_info(comp)}
    if action == "add":
        ctrl = _comp(_need(a, "controller"))
        iface_name = a.get("interface") or "Resources"
        iface = next((i for i in _interfaces(ctrl) if i.Name == iface_name), None)
        if iface is None:
            raise ValueError("'%s' has no interface '%s'. Interfaces: %s" % (ctrl.Name, iface_name, [i.Name for i in _interfaces(ctrl)]))
        count = max(1, min(50, int(a.get("count") or 1)))
        uri = _model_uri(a.get("resource") or "human")
        base = ctrl.WorldPositionMatrix.P
        spacing = float(a.get("spacing_mm") or 1000)
        created, failed = [], []
        for k in range(count):
            node = _app().loadVCMX(uri)
            comp = node.Component if hasattr(node, "Component") and node.Component is not None else node
            m = vc.vcMatrix.new()
            m.translateAbs(base.X + spacing * (k + 1), base.Y + float(a.get("offset_y_mm") or 1500), 0)
            comp.PositionMatrix = m
            ok = False
            for ri in _interfaces(comp):
                try:
                    if iface.canConnect(ri) or ri.canConnect(iface):
                        ok = bool(ri.connect(iface) or iface.connect(ri))
                        if ok:
                            break
                except Exception:
                    pass
            (created if ok else failed).append(comp.Name)
        w.LayoutModified = True
        out = {"controller": ctrl_info(ctrl), "added": created}
        if failed:
            out["not_connected"] = failed
        return out
    if action == "robot_stand":
        # Pick And Place Transport Controller as a floor stand for its robot. The catalog version is a ceiling frame,
        # tilted by rx=180, with a fixed robot configuration and a home pose for a hanging robot; a floor robot plugged
        # into it ends up upside down and fails with "Target unreachable".
        ctrl = _comp(_need(a, "controller"))
        robot = _comp(_need(a, "robot"))
        height = float(a.get("pedestal_height") if a.get("pedestal_height") is not None else 600)
        placed_by = None
        if a.get("station") and (a.get("x") is None or a.get("y") is None):
            # in front of the station: on its loading side (ResourcePositionFrame), facing it
            st = _comp(a["station"])
            front = _station_front(st)
            if front is None:
                raise ValueError("'%s' has no TransportIn with a ResourcePositionFrame, so its loading side is unknown; give x, y, rz." % st.Name)
            ppos, (ux, uy), fname = front
            reach = _prop_value(robot, "Reach")
            reach = float(reach) if isinstance(reach, (int, float)) else 1800.0
            fm = _named_frame_world(st, fname)
            offset = ((fm.P.X - ppos.X) ** 2 + (fm.P.Y - ppos.Y) ** 2) ** 0.5 if fm is not None else 0
            dist = float(a.get("distance_mm") or max(0.55 * reach, offset + 500))
            x, y = ppos.X + ux * dist, ppos.Y + uy * dist
            rz = math.degrees(math.atan2(-uy, -ux))
            placed_by = {"station": st.Name, "loading_side_frame": fname, "distance_mm": _r(dist)}
        else:
            x, y = float(_need(a, "x")), float(_need(a, "y"))
            rz = float(a.get("rz") or 0)
        # AutoHoming on: after each transport the robot returns to the joint values it had at the start of the run (the
        # standard pose set below), so it leaves the machine before the door closes. Without it the arm stays at the last
        # place position, e.g. inside a lathe. A palletizer (4 axes) only swings J1 back and forth after every part with
        # it, so there it is off unless asked for.
        try:
            n_joints = len(list(_robot(robot.Name)[1].Joints))
        except Exception:
            n_joints = 6
        homing = a.get("auto_homing")
        homing = (n_joints != 4) if homing is None else homing is not False
        settings = {"Looks": a.get("looks") or "Round", "PedestalHeight": height, "Configuration": "Automatic",
                    "AutoHoming::Enabled": homing}
        applied = {}
        for k, v in settings.items():
            p = _find_prop(ctrl, k)
            if p is not None:
                p.Value = v
                applied[k] = v
        ctrl.PositionMatrix = _matrix({"x": x, "y": y, "z": 0, "rx": 0, "ry": 0, "rz": rz})
        mount = next((i for i in _interfaces(ctrl) if i.Name.lower().startswith("robot") and not isinstance(i, vb.vcOneToManyInterface)), None)
        if mount is not None and getattr(mount, "ConnectedComponent", None) is None:
            rif = next((i for i in _interfaces(robot) if "positioner" in i.Name.lower()), None)
            if rif is not None:
                rif.connect(mount) or mount.connect(rif)
        ctrl.update()
        # set the world pose directly: the parent node's WorldPositionMatrix is not updated at once after moving the stand
        robot.WorldPositionMatrix = _matrix({"x": x, "y": y, "z": height, "rx": 0, "ry": 0, "rz": rz})
        robot.update()
        w.LayoutModified = True
        rp = robot.WorldPositionMatrix
        out = {"controller": ctrl.Name, "robot": robot.Name, "applied": applied, "robot_pose": _pose(rp),
               "upright": abs(rp.WPR.X) < 1 and abs(rp.WPR.Y) < 1,
               "note": "Robot base at z=%g on the stand. Check reach to the pick and place positions (targets about "
                       "300 mm above the part top with a downward tool) and that the stand does not overlap a conveyor." % height}
        if a.get("pedestal_diameter") is None and a.get("looks") in (None, "Round"):
            # the stand must be clearly larger than the robot's base (own geometry of its root node)
            try:
                b = robot.Geometry.BoundingBox.HalfDiagonal
                # round stand: the corners of the base must not stick out (diameter >= diagonal of the base)
                need = int(math.ceil(max(1.3 * 2 * max(b.X, b.Y), 1.05 * 2 * math.hypot(b.X, b.Y)) / 50.0) * 50)
            except Exception:
                need = 0
        else:
            need = float(a.get("pedestal_diameter") or 0)
        p = _find_prop(ctrl, "PedestalDiameter")
        if p is not None and need and (a.get("pedestal_diameter") is not None or float(p.Value) < need):
            p.Value = float(need)
            applied["PedestalDiameter"] = float(need)
            ctrl.update()
        if placed_by:
            out["placed_in_front_of"] = placed_by
        home = a.get("home", True)
        if home is not False:
            style = home if isinstance(home, str) else ("retracted" if placed_by else "standard")
            out["home_pose"] = _home_pose(robot, style)
            out["home_pose"]["style"] = style
        # the stand's script moves the robot to Track::RobotJointsOnMove; the catalog value has 6 entries
        try:
            q = [j.CurrentValue for j in _robot(robot.Name)[1].Joints]
            pj = _find_prop(ctrl, "Track::RobotJointsOnMove")
            if pj is not None:
                pj.Value = ",".join("%g" % round(v, 3) for v in q)
                applied["Track::RobotJointsOnMove"] = pj.Value
        except Exception:
            pass
        motion = _set_pnp_motion(ctrl, a.get("approach_motion") or "PTP",
                                 float(a.get("approach_mm") if a.get("approach_mm") is not None else 300))
        applied.update(motion["applied"])
        if motion.get("links"):
            out["links_updated"] = motion["links"]
        # the stand's height from the stations it serves (a high pallet line needs a higher stand than the default)
        names = a.get("stations") or ([a["station"]] if a.get("station") else [])
        if isinstance(names, str):
            names = [names]
        if names and a.get("pedestal_height") is None:
            part_h = float(a.get("part_height_mm") if a.get("part_height_mm") is not None else 200)
            appr = float(a.get("approach_mm") if a.get("approach_mm") is not None else 300)
            found = _best_stand_height(robot, names, part_h, appr)
            if found.get("height_mm") is not None:
                height = float(found["height_mm"])
                p = _find_prop(ctrl, "PedestalHeight")
                if p is not None:
                    p.Value = height
                    applied["PedestalHeight"] = height
                ctrl.update()
                robot.WorldPositionMatrix = _matrix({"x": x, "y": y, "z": height, "rx": 0, "ry": 0, "rz": rz})
                robot.update()
                out["robot_pose"] = _pose(robot.WorldPositionMatrix)
            out["pedestal_height_from_stations"] = found
        warn = _reach_warning(robot)
        if warn:
            out["warning"] = warn
        return out
    if action == "remove":
        ctrl = _comp(_need(a, "controller"))
        res = _comp(_need(a, "resource"))
        done = []
        for i in _interfaces(res):
            try:
                if isinstance(i, vb.vcOneToManyInterface):
                    if any(x.Name == ctrl.Name for x in i.ConnectedComponents):
                        i.disconnect(next(j for j in _interfaces(ctrl) if any(x.Name == res.Name for x in getattr(j, "ConnectedComponents", []))))
                        done.append(i.Name)
                elif i.ConnectedComponent is not None and i.ConnectedComponent.Name == ctrl.Name:
                    i.disconnect()
                    done.append(i.Name)
            except Exception as e:
                done.append("%s: %s" % (i.Name, e))
        if a.get("delete"):
            res.delete()
        w.LayoutModified = True
        return {"controller": ctrl_info(ctrl), "disconnected": done, "deleted": bool(a.get("delete"))}
    raise ValueError("Unknown action. Allowed: list, create_controller, add, remove")


def _best_stand_height(robot, names, part_h, approach, lo=200, hi=2000, step=50):
    """Height of the robot base above the floor (= pedestal height) at which the robot reaches the grasp and approach
    points of every station (and the lowest and highest layer of a pattern) with the largest joint margin: the middle
    of the heights that work, not the edge. The robot is not moved; the joint values are restored."""
    import vcRobotics as vr
    c, rc, _ = _robot(robot.Name)
    joints = list(rc.Joints)
    seed = [j.CurrentValue for j in joints]
    tools = list(rc.Tools)
    tool = tools[-1].Name if tools else ""
    root = c.WorldPositionMatrix
    base_pts, pats = [], []
    for n in names:
        comp = _comp(n)
        f, _ = _product_frame_world(comp)
        base_pts.append((f.P.X, f.P.Y, f.P.Z + part_h))
        base_pts.append((f.P.X, f.P.Y, f.P.Z + part_h + approach))
        pat = _pattern_positions(comp)
        if pat is not None:
            pats.append(pat)
    pts = _reach_points(base_pts, pats, part_h, approach, root)
    ok_heights, best = [], None
    try:
        for h in range(int(lo), int(hi) + 1, int(step)):
            m = vc.vcMatrix.new(root)
            m.P = vc.vcVector.new(root.P.X, root.P.Y, float(h))
            inv = vc.vcMatrix.new(m)
            inv.invert()
            margin = None
            for x, y, z in pts:
                e, q, _ = _reach_entry(c, rc, inv, m, joints, seed, tool, vr, x, y, z)
                if q is None:
                    margin = None
                    break
                margin = e.get("joint_margin", 0) if margin is None else min(margin, e.get("joint_margin", 0))
            if margin is not None:
                ok_heights.append(h)
                if best is None or margin > best[1] + 1e-9:
                    best = (h, margin)
    finally:
        for j, v in zip(joints, seed):
            j.CurrentValue = v
    top = max(p[2] for p in pts) if pts else 0
    res = {"stations": names, "part_height_mm": part_h, "approach_mm": approach, "points_checked": len(pts),
           "highest_point_z_mm": _r(top)}
    if best is None:
        res["height_mm"] = None
        res["note"] = ("No stand height between %d and %d mm reaches every station point from this position: move the "
                       "stand (vc_check_reach suggests where) or choose a robot with a larger reach." % (lo, hi))
        return res
    res["height_mm"] = best[0]
    res["joint_margin"] = _r(best[1])
    res["reachable_heights_mm"] = [min(ok_heights), max(ok_heights)]
    res["note"] = ("Stand height %d mm: of the heights %d..%d mm that reach every point of these stations, the one with the "
                   "largest joint margin; set as PedestalHeight." % (best[0], min(ok_heights), max(ok_heights)))
    return res


def _set_pnp_motion(ctrl, motion=None, approach_mm=None):
    """Motion of a Pick And Place Transport Controller: LinkDefaults::ApproachMotion (PTP or LIN; it is the motion of
    the WHOLE move to the approach point, i.e. the transfer from the previous station, not only the last bit) and the
    approach height (Pick/PlaceApproach Z, only raised, never lowered). The same on its existing transport links."""
    applied, links = {}, []
    if motion is not None:
        motion = str(motion).upper()
        if motion not in ("PTP", "LIN"):
            raise ValueError("approach_motion must be PTP or LIN.")

    def set_on(get, prefix, out):
        if motion is not None:
            p = get(prefix + "ApproachMotion")
            if p is not None and str(p.Value).upper() != motion:
                p.Value = motion
                out[prefix + "ApproachMotion"] = motion
        if approach_mm is not None:
            for key in ("PickApproach", "PlaceApproach"):
                p = get(prefix + key)
                if p is None:
                    continue
                v = p.Value
                try:
                    if abs(float(v.Z)) < approach_mm:
                        p.Value = vc.vcVector.new(v.X, v.Y, float(approach_mm))
                        out[prefix + key] = [_r(v.X), _r(v.Y), float(approach_mm)]
                except Exception:
                    pass

    set_on(lambda n: _find_prop(ctrl, n), "LinkDefaults::", applied)
    try:
        for l in _world().ProcessController.TransportSystem.Links:
            try:
                comp = l.Implementer.Component
            except Exception:
                comp = None
            if comp is None or comp.Name != ctrl.Name:
                continue
            props = {p.Name: p for p in l.Properties}
            changed = {}
            set_on(lambda n: props.get(n), "", changed)
            if changed:
                links.append({"from": l.Source.Component.Name, "to": l.Destination.Component.Name, "set": changed})
    except Exception:
        pass
    return {"applied": applied, "links": links}


def _pnp_transfer_warning(link):
    """Warning for a robot transport link that drives the transfer linearly between stations on different sides of
    the robot: the straight line can run through the robot itself (no error in VC unless joint limit tests are on)."""
    props = {p.Name: p.Value for p in link.Properties}
    if str(props.get("ApproachMotion", "")).upper() != "LIN":
        return None
    try:
        ctrl_comp = link.Implementer.Component
        robot = next((x for i in _interfaces(ctrl_comp) if not isinstance(i, vb.vcOneToManyInterface)
                      for x in [getattr(i, "ConnectedComponent", None)] if x is not None and _robot_or_none(x)), None)
        if robot is None:
            return None
        rp = robot.WorldPositionMatrix.P
        ang = []
        for comp in (link.Source.Component, link.Destination.Component):
            fp = _product_frame_world(comp)[0].P
            ang.append(math.degrees(math.atan2(fp.Y - rp.Y, fp.X - rp.X)))
        swing = abs((ang[1] - ang[0] + 180.0) % 360.0 - 180.0)
    except Exception:
        return None
    if swing <= 90.0:
        return None
    return ("Transfer is driven linearly (ApproachMotion=LIN): %s and %s are %.0f deg apart around %s's J1, so the straight "
            "line can run through the robot. Use ApproachMotion=PTP (approach_motion=PTP) and check with vc_check_reach."
            % (link.Source.Component.Name, link.Destination.Component.Name, swing, robot.Name))


def _robot_or_none(c):
    try:
        return _robot(c.Name)[1]
    except Exception:
        return None


MIN_GENERIC_REACH = 1400   # below this the Generic Articulated Robot looks folded: joint bodies keep their size, arms shrink


def _reach_warning(robot):
    """Warns when the Reach of a generic robot is set so small that its proportions break."""
    p = _find_prop(robot, "Reach")
    try:
        r = float(p.Value) if p is not None else None
    except Exception:
        r = None
    if r is not None and r < MIN_GENERIC_REACH:
        return ("Reach %g mm is small for this generic robot: its joint bodies keep their size, so the arm looks folded and "
                "collides with itself. Keep Reach >= %d mm (default 1800) and place the robot farther away "
                "(about 50-65 %% of the reach from its targets) instead." % (r, MIN_GENERIC_REACH))
    return None


def _home_pose(robot, style="standard"):
    """Standard pose of a 6-axis robot: J1=0, upper arm upright (J2=0), forearm horizontal (J3=90), wrist straight,
    tool pointing down (J5=+90 or -90, whichever points the flange down). 'retracted': upper arm leaned back (J2=-40),
    elbow folded (J3=130), tool close in front of the robot - for machine tending, so that the arm is out of the machine
    while it works (AutoHoming returns to this pose). Leaves other robots unchanged."""
    try:
        _, ctrl, _ = _robot(robot.Name)
    except Exception:
        ctrl = None
    if ctrl is None:
        return {"set": False, "reason": "no robot controller"}
    joints = list(ctrl.Joints)
    if len(joints) != 6:
        return _home_pose_other(robot, ctrl, joints)
    old = [j.CurrentValue for j in joints]
    j2, j3 = (-40.0, 130.0) if style == "retracted" else (0.0, 90.0)
    for j5 in (90.0, -90.0):
        vals = [0.0, j2, j3, 0.0, j5, 0.0]
        if _limit_violations(joints, vals):
            continue
        for j, v in zip(joints, vals):
            j.CurrentValue = v
        robot.update()
        f = ctrl.FlangeNode.WorldPositionMatrix if getattr(ctrl, "FlangeNode", None) is not None else None
        if f is None:
            break
        if f.A.Z < -0.9:  # flange Z axis (tool direction) points down
            return {"set": True, "joints": vals}
    for j, v in zip(joints, old):
        j.CurrentValue = v
    robot.update()
    return {"set": False, "reason": "no standard pose with the tool pointing down"}


def _home_pose_other(robot, ctrl, joints):
    """Home pose of a robot that is not a 6-axis arm (palletizer with 4 axes, SCARA ...): all joints 0 where that is
    inside the (coupled) limits, otherwise the middle of the range; with a 4-axis palletizer the parallelogram keeps
    the flange pointing down."""
    lo, hi = _static_limits(joints)
    vals = [0.0 if l <= 0.0 <= h else (l + h) / 2.0 for l, h in zip(lo, hi)]
    for _ in range(3):                         # coupled limits: move into the range at these values
        clo, chi = _joint_limits(joints, vals)
        vals = [min(max(v, l), h) for v, l, h in zip(vals, clo, chi)]
    if _limit_violations(joints, vals):
        return {"set": False, "reason": "no pose inside the coupled joint limits found"}
    for j, v in zip(joints, vals):
        j.CurrentValue = v
    robot.update()
    out = {"set": True, "joints": [_r(v) for v in vals]}
    try:
        f = ctrl.FlangeNode.WorldPositionMatrix
        out["tool_down"] = f.A.Z < -0.9
    except Exception:
        pass
    return out


# ---------------------------------------------------------------- Process Modeling diagnosis

def _prop_value(obj, name, default=None):
    p = _find_prop(obj, name)
    return p.Value if p is not None else default


def _in_connected(c):
    """Is the flow input (one-to-one interface whose name contains 'In') of a component connected?"""
    for i in _interfaces(c):
        if isinstance(i, vb.vcOneToManyInterface):
            continue
        n = i.Name.lower()
        # an input interface: "InInterface", "Input..."; "OutInterface" also contains "in" (in "interface")
        if (n.startswith("in") or "ininterface" in n or "input" in n) and not n.startswith("out"):
            try:
                return i.ConnectedComponent is not None, i.Name
            except Exception:
                return False, i.Name
    return None, None


def _is_conveyor(c):
    """A classic conveyor: a path behaviour (one-way/two-way path) between an input and an output interface."""
    try:
        for b in c.Behaviors:
            t = (str(b.Type) + " " + type(b).__name__).upper()
            if "PATH" in t and "PATHWAY" not in t:
                return True
    except Exception:
        pass
    return False


def _flow_interface(c, out):
    """The one-to-one flow interface of a component: output (OutInterface, Output...) or input, or None."""
    for i in _interfaces(c):
        if isinstance(i, vb.vcOneToManyInterface):
            continue
        n = i.Name.lower()
        if out and (n.startswith("out") or "outinterface" in n or "output" in n):
            return i
        if not out and (n.startswith("in") or "ininterface" in n or "input" in n) and not n.startswith("out"):
            return i
    return None


def _next_in_flow(c):
    i = _flow_interface(c, True)
    try:
        return i.ConnectedComponent if i is not None else None
    except Exception:
        return None


def _conveyors_between(ts, src, dst, ctrl):
    """A conveyor transport link whose source feeds physically onto conveyors that end at the destination: the
    products travel on those conveyors, not through the link (seen: the destination took one product and hung)."""
    try:
        kind = (type(ctrl).__name__ + " " + str(getattr(ctrl, "Name", ""))).lower()
    except Exception:
        kind = ""
    if "conveyor" not in kind:
        return None
    chain, c = [], src.Component
    for _ in range(30):
        c = _next_in_flow(c)
        if c is None:
            return None
        if c.Name == dst.Component.Name:
            break
        if not _is_conveyor(c):
            return None
        chain.append(c.Name)
    else:
        return None
    if not chain:
        return None
    return ("%d conveyor(s) lie physically between %s and %s (%s) but are not part of this link: the products run on them "
            "and arrive at %s's input, not through the link. With %s plugged to the conveyor end, set its TransportIn "
            "Source to 'From Container' and drop the link." % (len(chain), src.Component.Name, dst.Component.Name,
                                                                 ", ".join(chain), dst.Component.Name, dst.Component.Name))


def flow_diagnose(a):
    """Explains why a Process Modeling layout does not run (or runs slower than expected): configuration checks
    (feeders, flow groups, flow steps, transport links, transport sources, controllers) and, if the simulation has run,
    what every process is doing right now."""
    w = _world()
    pc = w.ProcessController
    ts = pc.TransportSystem
    issues = []

    def issue(sev, where, msg, hint=None):
        d = {"severity": sev, "where": where, "message": msg}
        if hint:
            d["hint"] = hint
        issues.append(d)

    # processes and their components
    proc_comp, executors = {}, []
    for c in w.Components:
        for b in c.Behaviors:
            if "PROCESS_EXECUTOR" in str(b.Type):
                executors.append((c, b))
                for p in b.Processes:
                    proc_comp[p.Name] = (c, p)

    def first_transport_in(p):
        for s in p.Statements:
            if "TransportIn" in type(s).__name__:
                return s
        return None

    # feeders and the product types / flow groups they create
    feeders, fed_groups = [], {}
    for c in w.Components:
        fc = next((b for b in c.Behaviors if "PRODUCT_CREATOR" in str(b.Type)), None)
        if fc is None:
            continue
        mode = str(fc.FeedMode).split(".")[-1]
        types = []
        try:
            if mode == "SINGLE" and fc.Feed.Part is not None:
                types = [fc.Feed.Part]
        except Exception:
            pass
        info = {"component": c.Name, "mode": mode, "product_types": [t.Name for t in types],
                "flow_groups": [t.FlowGroup.Name if t.FlowGroup is not None else None for t in types]}
        feeders.append(info)
        for t in types:
            if t.FlowGroup is not None:
                fed_groups.setdefault(t.FlowGroup.Name, []).append((c.Name, t.Name))
        if mode == "SINGLE" and not types:
            issue("error", c.Name, "The feeder has no product type.", "vc_product_creator_mode component=%s mode=single product_type=..." % c.Name)
        if executors and any(e[0].Name == c.Name for e in executors):
            pass
    if not feeders:
        issue("warning", "layout", "No feeder (product creator) in the layout, so no products are created.",
              "Use the classic Feeder from the eCatalog (Feeders > Feeder) in front of a conveyor.")

    groups = list(pc.FlowGroupManager.Groups)
    links = list(ts.Links)
    used_in_flow = set()
    for g in groups:
        steps = _flow_steps(pc, g)
        for st in steps:
            used_in_flow.update(st)
        fed = fed_groups.get(g.Name)
        if fed and not steps:
            issue("error", g.Name, "Flow group '%s' (product type %s of feeder %s) has no flow steps: its products have nowhere to go."
                  % (g.Name, fed[0][1], fed[0][0]), "vc_process_flow flow_group='%s' steps=[first process, next process, ...]" % g.Name)
        if steps and not fed:
            feeder_groups = ", ".join("%s (%s)" % (k, v[0][0]) for k, v in fed_groups.items()) or "none"
            issue("warning", g.Name, "Flow group '%s' has flow steps, but no feeder creates its product types %s. Feeders create: %s."
                  % (g.Name, [t.Name for t in g.ProductTypes], feeder_groups),
                  "Put the flow steps into the flow group of the feeder's product type (vc_process_flow flow_group=...).")
        if not steps and not fed and not list(g.ProductTypes):
            issue("info", g.Name, "Flow group '%s' is empty and unused." % g.Name, "vc_process_cleanup removes unused flow groups.")
        if not steps:
            continue
        # first step: where do its products come from?
        for pid in steps[0]:
            if pid not in proc_comp:
                continue
            c, p = proc_comp[pid]
            tin = first_transport_in(p)
            src = _prop_value(tin, "Source") if tin is not None else None
            if src == "From Previous Process":
                incoming = [l for l in links if l.Destination.Component.Name == c.Name and l.SupportedGroup == g]
                if not incoming:
                    issue("error", "%s.%s" % (c.Name, pid),
                          "First flow step '%s' waits for a product from a previous process (TransportIn Source 'From Previous Process'), "
                          "but nothing delivers to it in flow group '%s'." % (pid, g.Name),
                          "If the parts come on a conveyor, use a process whose TransportIn takes them 'From Container' "
                          "(e.g. 'From Conveyor Process' plugged to the conveyor end with vc_connect), or set Source to 'From Container'.")
            elif src == "From Container" and not any("PRODUCT_CREATOR" in str(b.Type) or "Creator" in b.Name for b in c.Behaviors):
                ok, name = _in_connected(c)
                if ok is False:
                    issue("error", c.Name, "'%s' takes products 'From Container' but its %s is not connected: parts on the conveyor never reach it."
                          % (c.Name, name), "vc_connect component_a=<conveyor> component_b=%s (conveyor end OutInterface to its InInterface)" % c.Name)
        # consecutive steps
        for k in range(len(steps) - 1):
            prev_comps = [proc_comp[x][0].Name for x in steps[k] if x in proc_comp]
            for pid in steps[k + 1]:
                if pid not in proc_comp:
                    issue("error", g.Name, "Flow step process '%s' does not exist." % pid)
                    continue
                c, p = proc_comp[pid]
                tin = first_transport_in(p)
                src = _prop_value(tin, "Source") if tin is not None else None
                if src == "From Previous Process":
                    ok = [l for l in links if l.Destination.Component.Name == c.Name and l.Source.Component.Name in prev_comps
                          and l.SupportedGroup == g]
                    if not ok:
                        issue("error", "%s.%s" % (c.Name, pid),
                              "No transport link from %s to %s in flow group '%s', but %s's TransportIn expects the previous process."
                              % (" / ".join(prev_comps), c.Name, g.Name, c.Name),
                              "vc_transport_link action=create from=%s to=%s flow_group='%s' controller=<robot controller or interpolating>"
                              % (prev_comps[0] if prev_comps else "?", c.Name, g.Name))
                elif src == "From Container":
                    ok, name = _in_connected(c)
                    if ok is False:
                        issue("warning", c.Name, "%s takes products 'From Container' (physically, e.g. from a conveyor), but its %s "
                              "is not connected." % (c.Name, name),
                              "Connect the conveyor to it, or set its TransportIn Source to 'From Previous Process' and create a transport link.")
    # links that the flow does not use, and controllers without robot
    for l in links:
        g = l.SupportedGroup
        steps = _flow_steps(pc, g) if g is not None else []
        s_name, d_name = l.Source.Component.Name, l.Destination.Component.Name
        used = False
        for k in range(len(steps) - 1):
            if any(x in proc_comp and proc_comp[x][0].Name == s_name for x in steps[k]) and \
               any(x in proc_comp and proc_comp[x][0].Name == d_name for x in steps[k + 1]):
                used = True
        if not used:
            issue("info", "%s -> %s" % (s_name, d_name), "Transport link in flow group '%s' is not used by that group's flow steps."
                  % (g.Name if g is not None else None), "vc_transport_link action=delete from=%s to=%s flow_group='%s'" % (s_name, d_name, g.Name if g else ""))
        try:
            comp = l.Implementer.Component
        except Exception:
            comp = None
        if comp is not None:
            for i in _interfaces(comp):
                # the robot mount of a controller (e.g. RobotPnP); not the signal plugs Conn_GraspSignal_..._Robot_...
                if not isinstance(i, vb.vcOneToManyInterface) and i.Name.lower().startswith("robot"):
                    try:
                        if i.ConnectedComponent is None:
                            issue("error", comp.Name, "Transport controller '%s' (link %s -> %s) has no robot connected to its %s."
                                  % (comp.Name, s_name, d_name, i.Name), "vc_connect component_a=<robot> component_b=%s" % comp.Name)
                    except Exception:
                        pass
    # Pick And Place controller: its stand must fit the robot (default is a ceiling frame with a fixed configuration
    # and a home pose for a hanging robot; a floor robot then fails with "Target unreachable" after the first part)
    for c in w.Components:
        looks = _prop_value(c, "Looks")
        if looks is None or _prop_value(c, "AutoHoming::Enabled") is None:
            continue
        robot = None
        for i in _interfaces(c):
            if i.Name.lower().startswith("robot") and not isinstance(i, vb.vcOneToManyInterface):
                try:
                    robot = i.ConnectedComponent
                except Exception:
                    robot = None
        if robot is None:
            continue
        cp, rp = c.WorldPositionMatrix.P, robot.WorldPositionMatrix.P
        hanging = rp.Z > cp.Z + 1000
        far = ((cp.X - rp.X) ** 2 + (cp.Y - rp.Y) ** 2) ** 0.5 > 300
        if looks == "CeilingMountFrame" and not hanging:
            issue("error", c.Name, "'%s' is a ceiling mount frame (Looks=CeilingMountFrame, Configuration=%s, AutoHoming for a hanging robot), "
                  "but robot %s stands below it. Typical result: 'Target unreachable' after the first part."
                  % (c.Name, _prop_value(c, "Configuration"), robot.Name),
                  "For a floor robot: vc_set_property %s Looks='Round', PedestalHeight=600, Configuration='Automatic', "
                  "AutoHoming::Enabled=false; put the controller where the robot stands and the robot on top (z = PedestalHeight)." % c.Name)
        rw = robot.WorldPositionMatrix.WPR
        if rp.Z < 1500 and (abs(abs(rw.X) - 180) < 10 or abs(abs(rw.Y) - 180) < 10):
            issue("error", robot.Name, "Robot %s stands upside down (rx=%d, ry=%d) at z=%d, like a ceiling mount on the floor."
                  % (robot.Name, round(rw.X), round(rw.Y), round(rp.Z)),
                  "vc_pm_resources action=robot_stand controller=%s robot=%s x=... y=... (sets the stand upright and the robot on top)"
                  % (c.Name, robot.Name))
        if far:
            issue("warning", c.Name, "Robot %s is %d mm away from its controller's stand %s; the stand and the robot should be at the same place."
                  % (robot.Name, int(((cp.X - rp.X) ** 2 + (cp.Y - rp.Y) ** 2) ** 0.5), c.Name),
                  "vc_set_transform %s to the robot position (or move the robot onto it)." % c.Name)

    # robot links that drive the transfer linearly across the robot
    for l in links:
        warn = _pnp_transfer_warning(l)
        if warn:
            issue("warning", "%s -> %s" % (l.Source.Component.Name, l.Destination.Component.Name), warn,
                  "vc_pm_resources action=robot_stand ... approach_motion=PTP, then vc_check_reach")

    # conveyors in the product flow whose end is open: what reaches the end is removed without a message
    conveyors = [c for c in w.Components if _is_conveyor(c)]
    for c in conveyors:
        out_if, in_if = _flow_interface(c, True), _flow_interface(c, False)
        if out_if is None or in_if is None:
            continue
        try:
            fed = in_if.ConnectedComponent is not None
            open_end = out_if.ConnectedComponent is None
        except Exception:
            continue
        if fed and open_end:
            issue("warning", c.Name, "Conveyor %s gets products (its %s is connected) but its %s is open: products that reach "
                  "its end leave the layout without a message." % (c.Name, in_if.Name, out_if.Name),
                  "vc_connect component_a=%s component_b=<next conveyor or process> (OutInterface to its InInterface); "
                  "after changing ports or interfaces of a component, check its connections again." % c.Name)

    # a process plugged to a conveyor end that still waits for a transport link
    for c, ex in executors:
        in_if = _flow_interface(c, False)
        try:
            up = in_if.ConnectedComponent if in_if is not None else None
        except Exception:
            up = None
        if up is None or not _is_conveyor(up):
            continue
        for p in ex.Processes:
            tin = first_transport_in(p)
            if tin is not None and _prop_value(tin, "Source") == "From Previous Process":
                issue("warning", "%s.%s" % (c.Name, p.Name),
                      "%s is plugged to the end of conveyor %s, but its TransportIn takes products 'From Previous Process' "
                      "(transport link). Typical result: it takes one product and then waits." % (c.Name, up.Name),
                      "Set the TransportIn Source of %s to 'From Container' (vc_process_edit) so that it takes what the "
                      "conveyor brings." % p.Name)

    # transport controllers that are not used by a link, or whose robot mount is empty
    linked = set()
    for l in links:
        try:
            if l.Implementer.Component is not None:
                linked.add(l.Implementer.Component.Name)
        except Exception:
            pass
    for c in w.Components:
        if not _is_transport_controller(c) or c.Name in linked:
            continue
        for i in _interfaces(c):
            if not isinstance(i, vb.vcOneToManyInterface) and i.Name.lower().startswith("robot"):
                try:
                    if i.ConnectedComponent is None:
                        issue("warning", c.Name, "Transport controller '%s' has no robot connected to its %s." % (c.Name, i.Name),
                              "vc_connect component_a=<robot> component_b=%s" % c.Name)
                except Exception:
                    pass
    for pid, (c, p) in proc_comp.items():
        if pid not in used_in_flow:
            issue("warning", "%s.%s" % (c.Name, pid), "Process '%s' is not used in any flow group." % pid,
                  "Add it to the flow steps of the product's flow group (vc_process_flow).")

    # runtime state
    sim_time = vc.getSimulation().SimTime
    states = []
    if sim_time > 0:
        for c, ex in executors:
            st = ex.CurrentStatement
            stats = next((b for b in c.Behaviors if type(b).__name__ == "vcStatistics"), None)
            d = {"component": c.Name}
            if st is not None:
                tn = type(st).__name__[2:].replace("Statement", "")
                d["current_statement"] = "%d %s" % (st.Index, tn)
                src = _prop_value(st, "Source")
                if tn == "TransportIn":
                    d["waiting_for"] = ("a product from the previous process (transport link)" if src == "From Previous Process"
                                        else "a product to arrive physically (conveyor, container)" if src == "From Container" else src)
                elif tn == "TransportOut":
                    d["waiting_for"] = "the hand-over to the next process (destination busy, transport controller busy or no link)"
            if stats is not None:
                try:
                    d["state"] = str(stats.State)
                    d["parts_entered"] = int(stats.PartsEntered)
                    d["parts_exited"] = int(stats.PartsExited)
                except Exception:
                    pass
            if d.get("parts_entered") == 0 and d.get("current_statement", "").endswith("TransportIn"):
                d["note"] = "has not received any product yet"
            states.append(d)
    if sim_time > 0:
        balance = _product_balance(w)
        lost = [b for b in balance if b["missing"] > 0]
        for b in lost:
            issue("warning", b["component"], "%d product(s) disappeared in %s: entered %d = exited %d + current %d + %d missing."
                  % (b["missing"], b["component"], b["entered"], b["exited"], b["current"], b["missing"]),
                  "Products leave the flow here without a sink, e.g. at an open conveyor end or a deleted container.")
        if balance:
            out_balance = balance
        else:
            out_balance = None
    else:
        out_balance = None
    errors = []
    try:
        for m in list(_app().MessageService.Messages)[-60:]:
            text = m.Text
            if "rror" in str(getattr(m, "Level", "")) or "Error" in text[:40] or "out of reach" in text:
                errors.append(text[:200])
    except Exception:
        pass
    order = {"error": 0, "warning": 1, "info": 2}
    issues.sort(key=lambda d: order.get(d["severity"], 3))
    out = {"simulation_time_s": _r(sim_time), "issues": issues, "feeders": feeders,
           "flow_groups": [{"name": g.Name, "product_types": [t.Name for t in g.ProductTypes], "steps": _flow_steps(pc, g)} for g in groups],
           "transport_links": [{"from": l.Source.Component.Name, "to": l.Destination.Component.Name,
                                "flow_group": l.SupportedGroup.Name if l.SupportedGroup else None,
                                "controller": getattr(l.Implementer, "Name", None)} for l in links]}
    if states:
        out["processes_now"] = states
    if out_balance:
        out["product_balance"] = out_balance
    if errors:
        out["recent_errors"] = errors[-10:]
        out["recent_errors_note"] = "Errors from the Output panel; they can also come from earlier runs."
    if not issues:
        out["note"] = "No configuration problem found." + (" See processes_now for what each process is doing." if states else
                                                          " Run the simulation (vc_simulation_run) and call this again to see the runtime state.")
    return out


def _is_sink(c):
    if "sink" in c.Name.lower():
        return True
    try:
        for b in c.Behaviors:
            if "SINK" in str(b.Type).upper() or "Sink" in type(b).__name__:
                return True
            if "PROCESS_EXECUTOR" in str(b.Type):
                for p in b.Processes:
                    if any(n in type(st).__name__ for st in p.Statements for n in ("Sink", "Remove", "Delete")):
                        return True
    except Exception:
        pass
    return False


def _product_balance(w):
    """Products per component from the statistics: entered = exited + current, otherwise some disappeared.
    Sinks (which remove products on purpose) and feeders (which create them) are left out."""
    out = []
    for c in w.Components:
        st = next((b for b in c.Behaviors if type(b).__name__ == "vcStatistics"), None)
        if st is None or _is_sink(c):
            continue
        try:
            e, x, cur = int(st.PartsEntered), int(st.PartsExited), int(st.PartsCurrent)
        except Exception:
            continue
        if e == 0 and x == 0:
            continue
        if any("PRODUCT_CREATOR" in str(b.Type) for b in c.Behaviors):
            continue
        out.append({"component": c.Name, "entered": e, "exited": x, "current": cur, "missing": e - x - cur})
    return out


def process_cleanup(a):
    """Lists (and with apply=true deletes) flow groups and product types that nothing uses: no feeder creates the
    product type, no assembly or flow step needs it, and the flow group has no flow steps and no used product types."""
    w = _world()
    pc = w.ProcessController
    used_types = set()
    for c in w.Components:
        fc = next((b for b in c.Behaviors if "PRODUCT_CREATOR" in str(b.Type)), None)
        if fc is not None:
            try:
                if fc.Feed.Part is not None:
                    used_types.add(fc.Feed.Part.Name)
            except Exception:
                pass
    for pat in pc.AssemblyPatternManager.Patterns:
        for s in pat.Slots:
            if s.Item.DefaultProductType is not None:
                used_types.add(s.Item.DefaultProductType.Name)
    unused_types = [t for t in pc.ProductTypeManager.ProductTypes
                    if t.Name != "Any" and t.Name not in used_types and type(t).__name__ != "vcAssemblyProductType"]
    unused_groups = []
    for g in pc.FlowGroupManager.Groups:
        steps = _flow_steps(pc, g)
        if not steps and all(t in unused_types or t.Name not in used_types for t in g.ProductTypes) \
                and not any(t.Name in used_types for t in g.ProductTypes):
            unused_groups.append(g)
    out = {"unused_product_types": [t.Name for t in unused_types], "unused_flow_groups": [g.Name for g in unused_groups]}
    if a.get("apply"):
        deleted = []
        # names first: VC removes a flow group by itself when its last product type is deleted, and touching the
        # invalidated wrapper afterwards raises
        for t, name in [(t, t.Name) for t in unused_types]:
            try:
                t.delete()
                deleted.append(name)
            except Exception as e:
                out.setdefault("errors", []).append("%s: %s" % (name, e))
        for g, name in [(g, out["unused_flow_groups"][k]) for k, g in enumerate(unused_groups)]:
            try:
                if getattr(g, "IsValid", True):
                    g.delete()
                deleted.append(name)
            except Exception as e:
                if "invalidated" in str(e):
                    deleted.append(name)
                else:
                    out.setdefault("errors", []).append("%s: %s" % (name, e))
        out["deleted"] = deleted
        w.LayoutModified = True
    else:
        out["note"] = "Nothing deleted. Call again with apply=true to delete these."
    return out


# ---------------------------------------------------------------- Reach check before the first run

def _product_frame_world(c):
    """World pose where a station holds the product: the ProductPositionFrame of its first TransportIn statement
    (e.g. MainFrame), else the component origin."""
    name = None
    for b in c.Behaviors:
        if "PROCESS_EXECUTOR" in str(b.Type):
            for p in b.Processes:
                for s in p.Statements:
                    if "TransportIn" in type(s).__name__:
                        name = _prop_value(s, "ProductPositionFrame")
                        break
    if name is not None and not isinstance(name, str):
        # the property holds the frame feature itself
        try:
            node = getattr(name, "Node", None)
            if node is not None:
                return node.WorldPositionMatrix * name.NodePositionMatrix, name.Name
        except Exception:
            pass
        name = getattr(name, "Name", None)
    if name:
        # frame features can sit on any node of the station
        def walk_feat(f):
            yield f
            for ch in f.Children:
                yield from walk_feat(ch)

        def walk_node(nd, depth=0):
            yield nd
            if depth < 10:
                for ch in nd.Children:
                    owner = getattr(ch, "Component", None)
                    if owner is None or owner.Name == c.Name:
                        yield from walk_node(ch, depth + 1)
        for nd in walk_node(c):
            try:
                for f in walk_feat(nd.RootFeature):
                    if f.Name == name and type(f).__name__ == "vcFrameFeature":
                        return nd.WorldPositionMatrix * f.NodePositionMatrix, name
            except Exception:
                continue
    return c.WorldPositionMatrix, "origin"


def _named_frame_world(c, ref):
    """World matrix of a frame feature of component c, given as the feature itself or by name (any node of c)."""
    if ref is None:
        return None
    if not isinstance(ref, str):
        try:
            node = getattr(ref, "Node", None)
            if node is not None:
                return node.WorldPositionMatrix * ref.NodePositionMatrix
        except Exception:
            pass
        ref = getattr(ref, "Name", None)
        if not ref:
            return None

    def walk_feat(f):
        yield f
        for ch in f.Children:
            yield from walk_feat(ch)

    def walk_node(nd, depth=0):
        yield nd
        if depth < 10:
            for ch in nd.Children:
                owner = getattr(ch, "Component", None)
                if owner is None or owner.Name == c.Name:
                    yield from walk_node(ch, depth + 1)
    for nd in walk_node(c):
        try:
            for f in walk_feat(nd.RootFeature):
                if f.Name == ref and type(f).__name__ == "vcFrameFeature":
                    return nd.WorldPositionMatrix * f.NodePositionMatrix
        except Exception:
            continue
    return None


def _station_front(c):
    """Loading side of a station: VC's processes say where the resource (robot, human, AGV) stands to load them - the
    ResourcePositionFrame of the first TransportIn (e.g. 'ResourceLocation' in front of a machine door). Returns
    (product position, unit vector from the product towards the resource side, frame name) or None."""
    for b in c.Behaviors:
        if "PROCESS_EXECUTOR" not in str(b.Type):
            continue
        for p in b.Processes:
            for s in p.Statements:
                if type(s).__name__ != "vcTransportInStatement":
                    continue
                rref = _prop_value(s, "ResourcePositionFrame")
                rm = _named_frame_world(c, rref)
                if rm is None:
                    return None
                pm, _ = _product_frame_world(c)
                dx, dy = rm.P.X - pm.P.X, rm.P.Y - pm.P.Y
                ln = (dx * dx + dy * dy) ** 0.5
                if ln < 1:
                    return None
                # square to the machine: snap the direction to the nearest axis of the station (front, back, left, right);
                # the product frame (e.g. a lathe chuck) is often off-centre, which would turn the robot by an odd angle
                cm = c.WorldPositionMatrix
                axes = [(cm.N.X, cm.N.Y), (-cm.N.X, -cm.N.Y), (cm.O.X, cm.O.Y), (-cm.O.X, -cm.O.Y)]
                ux, uy = max(axes, key=lambda v: v[0] * dx + v[1] * dy)
                n = (ux * ux + uy * uy) ** 0.5 or 1.0
                return pm.P, (ux / n, uy / n), getattr(rref, "Name", rref)
    return None


def _robot_pnp_controller(robot):
    """The Pick And Place Transport Controller the robot is plugged into (robot stand), or None."""
    for c in _world().Components:
        if c is robot or not _is_transport_controller(c) or _find_prop(c, "LinkDefaults::ApproachMotion") is None:
            continue
        for i in _interfaces(c):
            try:
                if isinstance(i, vb.vcOneToManyInterface):
                    if any(x.Name == robot.Name for x in i.ConnectedComponents):
                        return c
                elif i.ConnectedComponent is not None and i.ConnectedComponent.Name == robot.Name:
                    return c
            except Exception:
                pass
    return None


def _approach_z(v, default):
    try:
        return abs(float(v.Z))
    except Exception:
        return default


def _robot_body_radius(robot):
    """Horizontal radius around J1 that the robot's own body takes (base geometry plus a margin for tool and part)."""
    try:
        b = robot.Geometry.BoundingBox.HalfDiagonal
        r = max(b.X, b.Y)
        if r > 1:
            return r + 150.0
    except Exception:
        pass
    return 400.0


def _ik(ctrl, inv, m, seed, cfg, tool, vr):
    """Joint values for the world matrix m in configuration cfg (seeded with seed), or None if not reachable."""
    mt = ctrl.createTarget()
    mt.TargetMode = vr.vcMotionTargetMode.ROBOTROOT
    if tool:
        mt.ToolName = tool
    mt.JointValues = seed
    mt.RobotConfig = cfg
    mt.Target = inv * m
    try:
        if int(list(mt.getConfigWarnings())[cfg]) != 0:
            return None
    except Exception:
        return None
    return list(mt.JointValues)


def _wrap180(a):
    return (a + 180.0) % 360.0 - 180.0


_IK_STATUS = {1: "unreachable", 2: "joint limit", 3: "unreachable", 4: "singular", 5: "unreachable", 6: "joint limit",
              7: "unreachable"}


def _reach_entry(c, ctrl, inv, root, joints, seed, tool, vr, x, y, z):
    """Reachability of the point (x, y, z) with the tool pointing down: (entry, joint values or None, configuration)."""
    m = _down_matrix(x, y, z)
    entry = {"z_mm": _r(z)}
    best, best_q, best_cfg = -1.0, None, None
    try:
        mt = ctrl.createTarget()
        mt.TargetMode = vr.vcMotionTargetMode.ROBOTROOT
        if tool:
            mt.ToolName = tool
        mt.JointValues = seed
        mt.Target = inv * m
        warnings = [int(w) for w in mt.getConfigWarnings()]
        ok = [k for k, wv in enumerate(warnings) if wv == 0]
        for cfg in ok:
            jv = _ik(ctrl, inv, m, seed, cfg, tool, vr)
            if jv is None or _limit_violations(joints, jv):
                continue
            lo, hi = _joint_limits(joints, jv)
            mg = min(min(v - l, h - v) / max(1e-6, h - l) for v, l, h in zip(jv, lo, hi))
            if mg > best:
                best, best_q, best_cfg = mg, jv, cfg
        entry["reachable"] = best_q is not None
        if best_q is not None:
            entry["joint_margin"] = _r(best)
        elif ok:
            entry["status"] = ["joint limit (coupled limits of this robot)"]
        else:
            entry["status"] = sorted(set(_IK_STATUS.get(w, str(w)) for w in warnings))
    except Exception as e:
        # the IK failed with an error: fall back to a distance estimate so that the other targets are still checked
        entry["error"] = "inverse kinematics failed: %s" % e
        reach = _prop_value(c, "Reach")
        d3 = math.sqrt((x - root.P.X) ** 2 + (y - root.P.Y) ** 2 + (z - root.P.Z) ** 2)
        entry["distance_mm"] = _r(d3)
        if isinstance(reach, (int, float)):
            entry["reachable_estimate"] = d3 <= 0.95 * float(reach)
        entry["reachable"] = bool(entry.get("reachable_estimate", False))
    return entry, best_q, best_cfg


def _j1_convention(a0, a1, v0, step):
    """Zero direction and sense of J1 from the flange's angle about the robot's z axis (robot coordinates, degrees,
    counterclockwise from +x seen from above) at J1 = v0 (a0) and at J1 = v0 + step (a1): {"zero_deg", "sense"}, sense
    +1 = J1 turns counterclockwise seen from above, -1 = clockwise. None if the flange did not turn about z by about
    step (J1 not a vertical axis, or the flange on the axis)."""
    d = _wrap180(a1 - a0)
    if not 0.5 * abs(step) <= abs(d) <= 1.5 * abs(step):
        return None
    sense = 1 if d * step > 0 else -1
    return {"zero_deg": _r(_wrap180(a0 - sense * v0)), "sense": sense}


def _j1_value(rel, zero, sense):
    """J1 value that turns the robot towards the angle rel (robot coordinates, counterclockwise from +x)."""
    return sense * _wrap180(rel - zero)


def _j1_measure(c, ctrl):
    """Measures J1's zero direction and sense on this robot model instead of assuming them (KUKA's A1 turns clockwise
    seen from above, ABB's axis 1 counterclockwise): J1 is turned by 5 deg, the flange compared before and after, and
    J1 set back. Returns the convention with source 'measured', else the assumption with source 'assumed'."""
    assumed = {"zero_deg": 0.0, "sense": 1, "source": "assumed (could not be measured): J1 = 0 towards the robot's +x, "
                                                      "positive counterclockwise seen from above"}
    try:
        joints = list(ctrl.Joints)
        fl = getattr(ctrl, "FlangeNode", None)
        if not joints or fl is None:
            return assumed
        inv = c.WorldPositionMatrix
        inv.invert()
        j = joints[0]
        v0 = float(j.CurrentValue)
        lo, hi = _static_limits(joints)
        step = 5.0 if v0 + 5.0 <= hi[0] else -5.0

        def angle():
            m = inv * fl.WorldPositionMatrix
            return math.degrees(math.atan2(m.P.Y, m.P.X)), math.hypot(m.P.X, m.P.Y)
        a0, r0 = angle()
        try:
            j.CurrentValue = v0 + step
            a1, _ = angle()
            if abs(_wrap180(a1 - a0)) < 1e-3:
                try:
                    _app().render()
                except Exception:
                    pass
                a1, _ = angle()
        finally:
            j.CurrentValue = v0
        if r0 < 50:
            return assumed
        conv = _j1_convention(a0, a1, v0, step)
        if conv is None:
            return assumed
        conv["source"] = "measured (J1 turned by %g deg, flange compared, J1 set back)" % step
        return conv
    except Exception:
        return assumed


def _j1_describe(conv):
    return {"zero_deg": conv["zero_deg"], "positive": "counterclockwise" if conv["sense"] > 0 else "clockwise",
            "seen_from": "above", "source": conv["source"]}


def _j1_analysis(c, joints, root, targets, conv=None):
    """Angles of the targets as seen from the robot (robot coordinates) and the J1 value each one needs (with the
    measured zero direction and sense of J1) against the range of J1, and the turn of the robot that brings all of them
    inside with the smallest J1 swing between them. None for a robot without a limited J1."""
    if not joints:
        return None
    lo_all, hi_all = _static_limits(joints)
    lo, hi = lo_all[0], hi_all[0]
    if hi - lo >= 355:
        return None
    conv = conv or {"zero_deg": 0.0, "sense": 1, "source": "assumed"}
    zero, sense = conv["zero_deg"], conv["sense"]
    rz = _wrap180(root.WPR.Z)
    world = [(n, _wrap180(rel + rz)) for n, rel in targets]
    need = [(n, _j1_value(rel, zero, sense)) for n, rel in targets]
    rows = [{"target": n, "angle_to_robot_deg": _r(rel), "j1_deg": _r(q), "inside_j1": lo - 1e-6 <= q <= hi + 1e-6}
            for (n, rel), (_, q) in zip(targets, need)]
    res = {"j1_min_deg": _r(lo), "j1_max_deg": _r(hi), "robot_rz_deg": _r(rz), "convention": _j1_describe(conv),
           "targets": rows}
    if len(targets) >= 2:
        res["j1_swing_deg"] = _r(sum(abs(need[k + 1][1] - need[k][1]) for k in range(len(need) - 1)))
    if all(r["inside_j1"] for r in rows):
        return res
    res["suggestion"] = _j1_turn(world, lo, hi, rz, zero=zero, sense=sense)
    return res


def _j1_turn(world, lo, hi, rz_now, margin=5.0, zero=0.0, sense=1):
    """Robot rz (world) for which the J1 values of all targets lie inside J1's range: smallest J1 swing between the
    targets in their order, then targets centred in the range, then the smallest turn. None if no rz fits. zero and
    sense: J1's zero direction (robot coordinates) and sense (+1 counterclockwise, -1 clockwise seen from above)."""
    best = None
    mid = (lo + hi) / 2.0
    for rz10 in range(-1800, 1800, 5):
        rz = rz10 / 10.0
        rel = [_j1_value(_wrap180(a - rz), zero, sense) for _, a in world]
        if not all(lo + margin <= v <= hi - margin for v in rel):
            continue
        swing = sum(abs(rel[k + 1] - rel[k]) for k in range(len(rel) - 1))
        key = (round(swing, 1), round(max(abs(v - mid) for v in rel), 1), abs(_wrap180(rz - rz_now)))
        if best is None or key < best[0]:
            best = (key, rz, rel)
    if best is None:
        return None
    key, rz, rel = best
    out = {"rz_deg": _r(rz), "turn_deg": _r(_wrap180(rz - rz_now)),
           "j1_after_deg": {n: _r(v) for (n, _), v in zip(world, rel)}}
    if len(rel) >= 2:
        out["j1_swing_deg"] = _r(key[0])
    return out


def _pattern_positions(comp, frame=None):
    """Place positions of a TransportPatternIn statement of a station (palletizing): world points of every position,
    layer by layer, or None. Offset, PatternCount and PatternStep are read from the statement; the positions are
    relative to the frame given (name of a frame of the station), else its ProductPositionFrame, else the station's
    product frame. frame_source says which one was used."""
    for b in comp.Behaviors:
        if "PROCESS_EXECUTOR" not in str(b.Type):
            continue
        for proc in b.Processes:
            for st in proc.Statements:
                if type(st).__name__ != "vcTransportPatternInStatement":
                    continue
                cnt, step, off = _prop_value(st, "PatternCount"), _prop_value(st, "PatternStep"), _prop_value(st, "Offset")
                if cnt is None or step is None:
                    continue
                base, source = None, None
                if frame:
                    base = _named_frame_world(comp, frame)
                    if base is None:
                        raise ValueError("pattern_frame: %s has no frame '%s'." % (comp.Name, frame))
                    fname, source = frame, "pattern_frame (given)"
                if base is None:
                    try:
                        base = _named_frame_world(comp, _prop_value(st, "ProductPositionFrame"))
                        fname = getattr(_prop_value(st, "ProductPositionFrame"), "Name", None) or str(_prop_value(st, "ProductPositionFrame"))
                        source = "ProductPositionFrame of the TransportPatternIn"
                    except Exception:
                        base = None
                if base is None:
                    base, fname = _product_frame_world(comp)
                    source = "station's product frame (fallback: the TransportPatternIn has no usable ProductPositionFrame)"
                origin = base * off if off is not None else vc.vcMatrix.new(base)
                n = [max(1, int(round(v))) for v in (cnt.X, cnt.Y, cnt.Z)]
                st_ = [float(step.X), float(step.Y), float(step.Z)]
                pos = []
                for k in range(n[2]):
                    for j in range(n[1]):
                        for i in range(n[0]):
                            m = vc.vcMatrix.new(origin)
                            m.translateRel(i * st_[0], j * st_[1], k * st_[2])
                            pos.append(((i, j, k), (m.P.X, m.P.Y, m.P.Z)))
                return {"process": proc.Name, "count": n, "step": st_, "frame": fname, "frame_source": source,
                        "positions": pos}
    return None


def _check_pattern(c, ctrl, inv, root, joints, seed, tool, vr, pat, part_h, approach):
    """Grasp and approach point of every place position of a pattern, the full stack's height and the clearance of the
    carried part above the parts already placed in the same layer."""
    h = pat["step"][2] if pat["step"][2] > 1 else part_h
    bad, ok = [], 0
    for idx, (x, y, z) in pat["positions"]:
        g, gq, _ = _reach_entry(c, ctrl, inv, root, joints, seed, tool, vr, x, y, z + h)
        ap, aq, _ = _reach_entry(c, ctrl, inv, root, joints, seed, tool, vr, x, y, z + h + approach)
        if g.get("reachable") and ap.get("reachable"):
            ok += 1
        else:
            bad.append({"index": list(idx), "xyz": [_r(x), _r(y), _r(z)], "grasp": g.get("status") or g.get("reachable"),
                        "approach": ap.get("status") or ap.get("reachable")})
    zs = [p[1][2] for p in pat["positions"]]
    top = max(zs) + h
    res = {"process": pat["process"], "frame": pat["frame"], "frame_source": pat.get("frame_source"),
           "count": pat["count"], "step_mm": [_r(v) for v in pat["step"]],
           "positions": len(pat["positions"]), "reachable": ok, "unreachable_count": len(bad), "unreachable": bad[:20],
           "first_layer_z_mm": _r(min(zs)), "stack_top_z_mm": _r(top),
           "transit_clearance_mm": _r(approach - h)}
    warnings = []
    if bad:
        warnings.append("%d of %d place positions on %s are not reachable from above (first: index %s)." % (
            len(bad), len(pat["positions"]), pat["process"], bad[0]["index"]))
    if approach - h < 50:
        warnings.append("At the approach height the carried part is only %g mm above the parts already placed in the same "
                        "layer (approach %g mm, part %g mm high): set the place approach (LinkDefaults::PlaceApproach) to at "
                        "least %g mm." % (_r(approach - h), _r(approach), _r(h), _r(h + 100)))
    if warnings:
        res["warnings"] = warnings
    return res


def _down_matrix(x, y, z):
    m = vc.vcMatrix.new()
    m.translateAbs(x, y, z)
    m.rotateRelX(180)                           # tool pointing down
    return m


def _seg_axis_distance(ax, ay, bx, by, cx, cy):
    """Horizontal distance of the point (cx, cy) from the segment a-b."""
    dx, dy = bx - ax, by - ay
    L2 = dx * dx + dy * dy
    t = 0.0 if L2 < 1e-9 else max(0.0, min(1.0, ((cx - ax) * dx + (cy - ay) * dy) / L2))
    return math.hypot(ax + t * dx - cx, ay + t * dy - cy)


def _transfer_check(c, ctrl, inv, root, tool, motion, a_pt, b_pt, samples, vr):
    """Samples the move between two approach points the way the controller drives it: LIN = straight line in space
    (IK at every sample), PTP = straight line in joint space. Checks reach, the (coupled) joint limits, joint flips
    and whether the path runs through the robot's own body near J1."""
    joints = list(ctrl.Joints)
    problems = []
    res = {"from": a_pt["target"], "to": b_pt["target"], "motion": motion}
    qa, qb = a_pt["q"], b_pt["q"]
    pa, pb = a_pt["p"], b_pt["p"]
    ang = lambda p: math.degrees(math.atan2(p[1] - root.P.Y, p[0] - root.P.X))
    swing = abs((ang(pb) - ang(pa) + 180.0) % 360.0 - 180.0)
    res["j1_swing_deg"] = _r(swing)
    radius = _robot_body_radius(c)
    n = max(8, min(200, int(samples)))
    path = []
    if motion == "LIN":
        d = _seg_axis_distance(pa[0], pa[1], pb[0], pb[1], root.P.X, root.P.Y)
        res["closest_to_j1_mm"] = _r(d)
        if d < radius:
            problems.append("the straight line passes %.0f mm from the robot's J1 axis (its body takes about %.0f mm): "
                            "a linear transfer runs through the robot" % (d, radius))
        seed, cfg = list(qa), a_pt["cfg"]
        for k in range(1, n + 1):
            f = k / float(n)
            m = _down_matrix(pa[0] + (pb[0] - pa[0]) * f, pa[1] + (pb[1] - pa[1]) * f, pa[2] + (pb[2] - pa[2]) * f)
            q = _ik(ctrl, inv, m, seed, cfg, tool, vr)
            if q is None:
                problems.append("not reachable at %d %% of the straight line" % round(100 * f))
                break
            jump = max(abs(x - y) for x, y in zip(q, seed))
            if jump > 30.0:
                problems.append("joint flip at %d %% of the straight line (a joint jumps %.0f deg)" % (round(100 * f), jump))
            path.append((f, q))
            seed = q
    else:
        for k in range(1, n + 1):
            f = k / float(n)
            path.append((f, [x + (y - x) * f for x, y in zip(qa, qb)]))
    worst = None
    for f, q in path:
        bad = _limit_violations(joints, q)
        if bad:
            worst = worst or (f, bad)
    if worst:
        f, bad = worst
        problems.append("joint limits at %d %% of the transfer: %s" % (round(100 * f), ", ".join(
            "%s=%g outside %g..%g" % (b["joint"], b["value"], b["min"], b["max"]) for b in bad)))
    if motion == "LIN" and swing > 90.0:
        problems.append("pick and place are %.0f deg apart around J1; a linear transfer cuts across the robot" % swing)
    res["ok"] = not problems
    if problems:
        res["problems"] = problems
    return res


def _reach_points(names_pts, patterns, part_h, approach, root, cap=6):
    """The points that decide the robot's position: grasp and approach of every target, and of a pattern the place
    positions farthest from and nearest to the robot in its lowest and highest layer."""
    pts = list(names_pts)
    for pat in patterns:
        h = pat["step"][2] if pat["step"][2] > 1 else part_h
        pos = [p for _, p in pat["positions"]]
        if not pos:
            continue
        zs = sorted(set(round(p[2], 1) for p in pos))
        for zl in (zs[0], zs[-1]):
            layer = sorted((p for p in pos if abs(p[2] - zl) < 0.5),
                           key=lambda p: (p[0] - root.P.X) ** 2 + (p[1] - root.P.Y) ** 2)
            for x, y, z in layer[-cap // 2:] + layer[:1]:
                pts.append((x, y, z + h))
                pts.append((x, y, z + h + approach))
    return pts


def _reach_correction(c, ctrl, root, joints, seed, tool, vr, pts, toward, limit_s=30.0):
    """Smallest change of the robot base (raise by dz, move by s along the horizontal direction toward the targets) that
    makes every point reachable: coarse search in 100 mm steps ordered by |dz| + |s|, then refined in 25 mm steps.
    Returns (dz, s, checked) or (None, None, checked)."""
    import time
    t0 = time.time()
    ux, uy = toward
    order = list(range(len(pts)))
    checked = [0]

    def ok_at(dz, s):
        checked[0] += 1
        m = vc.vcMatrix.new(root)
        m.P = vc.vcVector.new(root.P.X + ux * s, root.P.Y + uy * s, root.P.Z + dz)
        inv = vc.vcMatrix.new(m)
        inv.invert()
        for k, idx in enumerate(order):
            x, y, z = pts[idx]
            _, q, _ = _reach_entry(c, ctrl, inv, m, joints, seed, tool, vr, x, y, z)
            if q is None:
                order.insert(0, order.pop(k))      # the point that failed is tried first next time
                return False
        return True

    grid = sorted(((dz, s) for dz in range(-500, 1001, 100) for s in range(-1500, 1501, 100) if (dz, s) != (0, 0)),
                  key=lambda v: (abs(v[0]) + abs(v[1]), abs(v[1])))
    found = None
    for dz, s in grid:
        if time.time() - t0 > limit_s:
            break
        if ok_at(dz, s):
            found = (dz, s)
            break
    if found is None:
        return None, None, checked[0]
    # refine: step back toward the current position in 25 mm steps while it still reaches everything
    dz, s = found
    for _ in range(8):
        better = False
        for ndz, ns in ((dz - 25 * (dz > 0) + 25 * (dz < 0), s), (dz, s - 25 * (s > 0) + 25 * (s < 0))):
            if (ndz, ns) != (dz, s) and (ndz, ns) != (0, 0) and time.time() - t0 < limit_s and ok_at(ndz, ns):
                dz, s, better = ndz, ns, True
                break
        if not better:
            break
    return dz, s, checked[0]


def check_reach(a):
    """Checks before the first run whether a robot reaches its pick and place stations from above: the grasp point
    on top of the part and the approach point above it, tool pointing down, with VC's inverse kinematics; and the
    transfer between the stations with the motion type the controller uses (LIN or PTP)."""
    import vcRobotics as vr
    c, ctrl, ex = _robot(a.get("component"))
    names = a.get("targets") or []
    if isinstance(names, str):
        names = [names]
    if not names:
        raise ValueError("Give targets: the stations (or other components) the robot picks from and places to.")
    pnp = _robot_pnp_controller(c)
    part_h = float(a.get("part_height_mm") if a.get("part_height_mm") is not None else 200)
    if a.get("approach_mm") is not None:
        approach = float(a["approach_mm"])
    elif pnp is not None:
        approach = max(_approach_z(_prop_value(pnp, "LinkDefaults::PickApproach"), 100.0),
                       _approach_z(_prop_value(pnp, "LinkDefaults::PlaceApproach"), 100.0))
    else:
        approach = 100.0
    motion = str(a.get("transfer_motion") or (pnp is not None and _prop_value(pnp, "LinkDefaults::ApproachMotion")) or "PTP").upper()
    if motion not in ("PTP", "LIN"):
        raise ValueError("transfer_motion must be PTP or LIN.")
    tools = list(ctrl.Tools)
    tool = a.get("tool") or (tools[-1].Name if tools else "")
    root = c.WorldPositionMatrix
    inv = c.WorldPositionMatrix
    inv.invert()
    joints = list(ctrl.Joints)
    seed = [j.CurrentValue for j in joints]
    # J1's zero direction and sense differ between makers: measured on this model (J1 turned 5 deg and set back)
    conv = _j1_measure(c, ctrl)
    out, points = [], []
    patterns, patterns_raw = [], []
    for n in names:
        comp = _comp(n)
        frame, fname = _product_frame_world(comp)
        res = {"target": comp.Name, "frame": fname}
        p = frame.P
        for label, dz in (("grasp", part_h), ("approach", part_h + approach)):
            entry, best_q, best_cfg = _reach_entry(c, ctrl, inv, root, joints, seed, tool, vr, p.X, p.Y, p.Z + dz)
            if best_q is not None and label == "approach":
                points.append({"target": comp.Name, "q": best_q, "cfg": best_cfg, "p": (p.X, p.Y, p.Z + dz)})
            res[label] = entry
        d = ((p.X - root.P.X) ** 2 + (p.Y - root.P.Y) ** 2) ** 0.5
        res["horizontal_distance_mm"] = _r(d)
        res["height_above_robot_base_mm"] = _r(p.Z + part_h - root.P.Z)
        res["angle_to_robot_deg"] = _r(_wrap180(math.degrees(math.atan2(p.Y - root.P.Y, p.X - root.P.X)) - root.WPR.Z))
        # a palletizing station: every place position of its pattern, not only the station's frame
        if a.get("pattern_positions", True) is not False:
            pat = _pattern_positions(comp, a.get("pattern_frame") if len(names) == 1 or a.get("pattern_frame_target") in (None, comp.Name) else None)
            if pat is not None:
                patterns_raw.append(pat)
                res["pattern"] = _check_pattern(c, ctrl, inv, root, joints, seed, tool, vr, pat, part_h, approach)
                patterns.append((comp.Name, res["pattern"]))
        out.append(res)
    bad = [r["target"] for r in out if not (r["grasp"]["reachable"] and r["approach"]["reachable"]) or
           (r.get("pattern") and r["pattern"]["unreachable_count"] > 0)]
    result = {"component": c.Name, "tool": tool, "part_height_mm": part_h, "approach_mm": approach, "targets": out,
              "all_reachable": not bad}
    if pnp is not None:
        result["controller"] = {"component": pnp.Name, "approach_motion": _prop_value(pnp, "LinkDefaults::ApproachMotion")}
    # the transfers: each target to the next one in the list (pick -> place), both approach points reachable
    if a.get("check_transfer", True) is not False and len(points) >= 2:
        saved = [j.CurrentValue for j in joints]
        try:
            transfers = [_transfer_check(c, ctrl, inv, root, tool, motion, points[k], points[k + 1],
                                         a.get("transfer_samples") or 40, vr) for k in range(len(points) - 1)]
        finally:
            for j, v in zip(joints, saved):
                j.CurrentValue = v
        result["transfer_motion"] = motion
        result["transfers"] = transfers
        result["transfers_ok"] = all(t["ok"] for t in transfers)
        if not result["transfers_ok"] and motion == "LIN":
            result["transfer_hint"] = ("The controller moves LINEARLY from one station to the next (ApproachMotion=LIN), and that "
                                       "line runs through the robot or out of its limits. Set ApproachMotion=PTP (vc_pm_resources "
                                       "action=robot_stand approach_motion=PTP, or the transport link) so that it turns about J1.")
    # J1: a target behind the robot is out of J1's range however close it is (seen: rz=90 with the station at 180 deg)
    result["j1_convention"] = _j1_describe(conv)
    j1 = _j1_analysis(c, joints, root, [(r["target"], r["angle_to_robot_deg"]) for r in out], conv)
    if j1 is not None:
        result["j1"] = j1
    pattern_warn = [w for _, pt in patterns for w in pt.get("warnings", [])]
    if pattern_warn:
        result["pattern_warnings"] = pattern_warn
    # the carried part starts below the top of a full stack: the move to the upper layers can sweep it into the stack
    for pname, pt in patterns:
        for r in out:
            if r["target"] == pname or not r["approach"].get("reachable"):
                continue
            bottom = r["approach"]["z_mm"] - part_h
            if bottom < pt["stack_top_z_mm"] - 1:
                result.setdefault("pattern_warnings", []).append(
                    "At the approach point of %s the carried part's bottom is at z=%g, below the top of the full stack on %s "
                    "(z=%g): the transfer to the upper layers can sweep the part into the stack. Raise the pick approach "
                    "(LinkDefaults::PickApproach) to at least %g mm or the infeed." % (
                        r["target"], _r(bottom), pname, pt["stack_top_z_mm"], _r(approach + pt["stack_top_z_mm"] - bottom + 50)))
    if bad:
        out_j1 = [t for t in (j1 or {}).get("targets", []) if not t["inside_j1"] and t["target"] in bad]
        if out_j1:
            s_ = j1.get("suggestion")
            result["hint"] = ("%s lie(s) outside the range of J1 (%g .. %g deg) as seen from the robot (%s): moving closer does "
                              "not help. %s" % (
                                  ", ".join(t["target"] for t in out_j1), j1["j1_min_deg"], j1["j1_max_deg"],
                                  ", ".join("%s at %g deg needs J1=%g" % (t["target"], t["angle_to_robot_deg"], t["j1_deg"]) for t in out_j1),
                                  ("Turn the robot by %g deg (world rz %g instead of %g; on a stand turn the stand)%s." % (
                                      s_["turn_deg"], s_["rz_deg"], j1["robot_rz_deg"],
                                      ", J1 then swings %g deg between the stations" % s_["j1_swing_deg"] if s_.get("j1_swing_deg") is not None else "")
                                   if s_ else "No orientation brings all targets into J1's range: place the robot between them.")))
        else:
            result["hint"] = ("Not reachable from above: %s. Move the robot closer (about half to two thirds of its reach away), "
                              "raise it on a stand if the targets are high above its base, or choose a robot with a larger reach." % ", ".join(bad))
            if a.get("suggest_correction", True) is not False:
                _add_correction(result, a, c, ctrl, root, joints, seed, tool, vr, out, patterns_raw, part_h, approach, bad)
    if any(not _is_number(j.MinValue) or not _is_number(j.MaxValue) for j in joints):
        result["coupled_limits"] = "This robot has coupled joint limits (e.g. J3 depends on J2); they were evaluated at every pose."
    warn = _reach_warning(c)
    if warn:
        result["warning"] = warn
    return result


def _add_correction(result, a, c, ctrl, root, joints, seed, tool, vr, out, patterns_raw, part_h, approach, bad):
    """C7 of a test report: instead of 'move closer / raise it', the concrete change of the robot base."""
    base_pts = []
    for r in out:
        comp = _comp(r["target"])
        frame, _ = _product_frame_world(comp)
        base_pts.append((frame.P.X, frame.P.Y, frame.P.Z + part_h))
        base_pts.append((frame.P.X, frame.P.Y, frame.P.Z + part_h + approach))
    pts = _reach_points(base_pts, patterns_raw, part_h, approach, root)
    # direction: toward the unreachable targets (their mean position), horizontal
    sx = sy = 0.0
    for r in out:
        if r["target"] in bad:
            f, _ = _product_frame_world(_comp(r["target"]))
            sx += f.P.X - root.P.X
            sy += f.P.Y - root.P.Y
    L = math.hypot(sx, sy)
    if L < 1e-6:
        return
    ux, uy = sx / L, sy / L
    saved = [j.CurrentValue for j in joints]
    try:
        dz, s, n = _reach_correction(c, ctrl, root, joints, seed, tool, vr, pts, (ux, uy),
                                     float(a.get("correction_time_s") or 30.0))
    finally:
        for j, v in zip(joints, saved):
            j.CurrentValue = v
    stand = _carrier_chain(c)
    if dz is None:
        result["correction"] = {"found": False, "poses_checked": n,
                                "text": "No base position within -500..+1000 mm height and +-1500 mm toward %s reaches every "
                                        "point: choose a robot with a larger reach or split the targets." % ", ".join(bad)}
        return
    corr = {"found": True, "raise_mm": dz, "move_toward_targets_mm": s, "direction_xy": [_r(ux), _r(uy)],
            "toward": bad, "poses_checked": n,
            "new_base_world": {"x": _r(root.P.X + ux * s), "y": _r(root.P.Y + uy * s), "z": _r(root.P.Z + dz)}}
    parts = []
    if dz:
        parts.append("%s by %d mm" % (("raise the stand %s" % stand[0]) if stand and dz > 0 else
                                      ("lower the stand %s" % stand[0]) if stand else
                                      "raise the robot (on a stand)" if dz > 0 else "lower the robot", abs(dz)))
    if s:
        parts.append("move it %d mm %s %s (dx=%d, dy=%d)" % (abs(s), "toward" if s > 0 else "away from", ", ".join(bad),
                                                            round(ux * s), round(uy * s)))
    corr["text"] = ("Smallest change found that reaches every grasp, approach and pattern point: %s. Check again with "
                    "vc_check_reach afterwards (other targets may move out of reach)." % " and ".join(parts))
    result["correction"] = corr


# ---------------------------------------------------------------- Modeling helpers (features, properties, links)

import re as _re

_EXPR_FUNCS = ("Tx", "Ty", "Tz", "Rx", "Ry", "Rz", "Sx", "Sy", "Sz")
# verified in VC 5.1 (feature expressions): trigonometry in radians, log = natural logarithm, min/max with two arguments
_EXPR_MATH = ("sin", "cos", "tan", "asin", "acos", "atan", "atan2", "sinh", "cosh", "tanh", "sqrt", "abs", "min", "max",
              "floor", "ceil", "round", "pow", "exp", "log", "log10", "mod")
_EXPR_HINTS = {"fmod": "mod(a, b)", "ln": "log(x) (natural logarithm)", "if": "condition ? a : b", "int": "floor(x)",
               "trunc": "floor(x) (for x >= 0)", "sign": "x < 0 ? -1 : 1", "hypot": "sqrt(a*a + b*b)", "clamp": "min(max(x, lo), hi)",
               "deg": "x * 57.2957795", "rad": "x * 0.0174532925", "pi": "3.14159265"}


def _check_expression(expr):
    """Checks a VC expression for wrongly spelled or unsupported functions. VC silently ignores 'TX(100)' (identity), and an
    unknown function makes the whole expression invalid without an error, so check before setting."""
    problems = []
    text = _re.sub(r'"[^"]*"', '""', expr or "")       # string literals (text features) are not checked
    for name in _re.findall(r"([A-Za-z_][A-Za-z0-9_]*)\s*\(", text):
        if name in _EXPR_FUNCS or name in _EXPR_MATH:
            continue
        fix = next((f for f in _EXPR_FUNCS + _EXPR_MATH if f.lower() == name.lower()), None)
        if fix:
            problems.append("'%s(' must be written '%s(' (VC ignores wrongly cased functions without an error)" % (name, fix))
        elif name.lower() in _EXPR_HINTS:
            problems.append("'%s(' is not supported in VC expressions; use %s" % (name, _EXPR_HINTS[name.lower()]))
        else:
            problems.append("unknown function '%s(' (transforms: %s; math: %s)" % (name, ", ".join(_EXPR_FUNCS), ", ".join(_EXPR_MATH)))
    if "**" in text:
        problems.append("'**' is not supported; use pow(a, b)")
    if text.count("(") != text.count(")"):
        problems.append("unbalanced parentheses")
    return problems


def _all_features(f):
    yield f
    for ch in f.Children:
        yield from _all_features(ch)


def _feature_names(c):
    names = set()
    for nd in [c] + _all_nodes(c):
        try:
            names.update(x.Name for x in _all_features(nd.RootFeature))
        except Exception:
            pass
    return names


def _all_nodes(c):
    out = []

    def walk(nd, depth):
        for ch in nd.Children:
            owner = getattr(ch, "Component", None)
            if owner is not None and owner.Name != c.Name:
                continue
            out.append(ch)
            if depth < 15:
                walk(ch, depth + 1)
    walk(c, 0)
    return out


def _unique_feature_name(c, base):
    names = _feature_names(c)
    if base not in names:
        return base
    k = 2
    while "%s_%d" % (base, k) in names:
        k += 1
    return "%s_%d" % (base, k)


def _find_feature(c, name, node=None):
    nodes = [node] if node is not None else [c] + _all_nodes(c)
    for nd in nodes:
        for f in _all_features(nd.RootFeature):
            if f.Name == name:
                return f, nd
    raise ValueError("Feature not found in %s: %s" % (c.Name, name))


def _node_of(c, name):
    if not name:
        return c
    n = c.findNode(name) if hasattr(c, "findNode") else None
    if n is None:
        raise ValueError("Node not found in %s: %s. Nodes: %s" % (c.Name, name, [x.Name for x in _all_nodes(c)]))
    return n


def _set_feature_props(f, props):
    applied, problems = {}, []
    for k, v in (props or {}).items():
        p = next((x for x in f.Properties if x.Name == k), None)
        if p is None:
            problems.append("%s: no property %s (has %s)" % (f.Name, k, [x.Name for x in f.Properties]))
            continue
        tname = type(p).__name__
        if "Expression" in tname:
            text = str(v)
            bad = _check_expression(text)
            if bad:
                raise ValueError("Expression %s.%s = %r: %s" % (f.Name, k, text, "; ".join(bad)))
            p.Value = text
        elif "Material" in tname and isinstance(v, str):
            m = _app().findMaterial(v) if hasattr(_app(), "findMaterial") else None
            if m is None:
                problems.append("material not found: %s" % v)
                continue
            p.Value = m
        else:
            p.Value = v
        applied[k] = str(p.Value)
    return applied, problems


def feature(a):
    """Features of a component: list, create (block, cylinder, sphere, cone, frame, transform, geometry), set, delete."""
    import vcFeatures as vf
    c = _comp(_need(a, "component"))
    node = _node_of(c, a.get("node"))
    action = (a.get("action") or "list").lower()
    if action == "list":
        def desc(f, depth):
            d = {"name": f.Name, "type": type(f).__name__.replace("vc", "").replace("Feature", "")}
            try:
                d["collider"] = str(f.Collider).split(".")[-1]
            except Exception:
                pass
            props = {x.Name: str(x.Value) for x in f.Properties if x.Name not in ("Name", "Visible")}
            if props:
                d["properties"] = props
            if depth < 8 and len(f.Children):
                d["children"] = [desc(x, depth + 1) for x in f.Children]
            return d
        return {"component": c.Name, "node": node.Name, "features": [desc(x, 0) for x in node.RootFeature.Children],
                "nodes": [x.Name for x in _all_nodes(c)]}
    if action == "create":
        kinds = {"block": "BLOCK", "cylinder": "CYLINDER", "sphere": "SPHERE", "cone": "CONE", "frame": "FRAME",
                 "transform": "TRANSFORM", "geometry": "GEOMETRY", "text": "TEXT", "linear_clone": "LINEAR_CLONE",
                 "mesh": "GEOMETRY"}
        kind = (a.get("type") or "block").lower()
        if kind not in kinds:
            raise ValueError("type: %s" % ", ".join(kinds))
        if kind == "mesh":
            return _create_mesh(a, c, node)
        parent = _find_feature(c, a["parent"], node)[0] if a.get("parent") else node.RootFeature
        name = _unique_feature_name(c, a.get("name") or kind.capitalize())
        f = parent.create(getattr(vf.vcFeatureType, kinds[kind]), name)
        props = dict(a.get("properties") or {})
        for k, v in (a.get("dims") or {}).items():
            props[k[0].upper() + k[1:]] = v
        applied, problems = _set_feature_props(f, props)
        if a.get("pose"):
            f.PositionMatrix = _matrix(a["pose"])
        if kind == "block" and a.get("centered"):
            # a block's origin is its corner; move it so that its centre is at the pose (or the origin)
            L = float(f.Properties["Length"].Value or 0) if "Length" in [x.Name for x in f.Properties] else 0
            W = float(f.Properties["Width"].Value or 0) if "Width" in [x.Name for x in f.Properties] else 0
            m = f.PositionMatrix
            m.translateRel(-L / 2.0, -W / 2.0, 0)
            f.PositionMatrix = m
        if a.get("collider"):
            f.Collider = getattr(vf.vcColliderType, str(a["collider"]).upper())
        if a.get("visible") is False:
            f.Visible = False
        c.rebuild()
        res = {"component": c.Name, "created": name, "type": kind, "applied": applied,
               "note": "A block's origin is its corner (0,0,0), not its centre; centered=true shifts it."}
        if name != (a.get("name") or name):
            res["renamed"] = "feature names must be unique within a component: '%s' was taken" % a.get("name")
        if problems:
            res["problems"] = problems
        return res
    if action == "set":
        f, _ = _find_feature(c, _need(a, "feature"), node if a.get("node") else None)
        applied, problems = _set_feature_props(f, a.get("properties"))
        if a.get("pose"):
            f.PositionMatrix = _matrix(a["pose"])
        c.rebuild()
        res = {"component": c.Name, "feature": f.Name, "applied": applied}
        if problems:
            res["problems"] = problems
        return res
    if action == "delete":
        f, _ = _find_feature(c, _need(a, "feature"), node if a.get("node") else None)
        n = f.Name
        f.delete()
        c.rebuild()
        return {"component": c.Name, "deleted": n}
    raise ValueError("action: list, create, set, delete")


def _mesh_sets(a):
    sets = a.get("sets")
    if not sets:
        sets = [{"points": a.get("points"), "triangles": a.get("triangles"), "material": a.get("material")}]
    out = []
    for k, st in enumerate(sets):
        pts = st.get("points") or []
        tris = st.get("triangles") or []
        if len(pts) < 3 or not tris:
            raise ValueError("sets[%d]: give points [[x, y, z], ...] (at least 3) and triangles [[i, j, k], ...]." % k)
        pts = [tuple(float(v) for v in q[:3]) for q in pts]
        if any(len(q) != 3 for q in pts):
            raise ValueError("sets[%d]: every point needs x, y and z." % k)
        tt = []
        for t in tris:
            t = [int(i) for i in t]
            if len(t) != 3 or min(t) < 0 or max(t) >= len(pts):
                raise ValueError("sets[%d]: triangle %s: three point indices from 0 to %d." % (k, t, len(pts) - 1))
            tt.append(t)
        out.append({"points": pts, "triangles": tt, "material": st.get("material"), "crease": st.get("crease_angle")})
    return out


def _create_mesh(a, c, node):
    """A geometry feature from triangle sets (points, triangles, material per set). VC shows such sets only after
    set.update(), setModified() and a rebuild; after a later rebuild of the component they can turn invisible although
    the data is still there (seen in VC 5.2): save_reload=true saves the component as .vcmx and loads it again, then the
    geometry comes from the file and stays."""
    import vcFeatures as vf
    import vcGeometry as vg
    sets = _mesh_sets(a)
    parent = _find_feature(c, a["parent"], node)[0] if a.get("parent") else node.RootFeature
    name = _unique_feature_name(c, a.get("name") or "Mesh")
    f = parent.create(vf.vcFeatureType.GEOMETRY, name)
    if a.get("pose"):
        f.PositionMatrix = _matrix(a["pose"])
    problems, ntri = [], 0
    for k, st in enumerate(sets):
        ts = f.Geometry.createGeometrySet(vg.vcGeometrySetType.TRIANGLE_SET)
        base = [ts.addPoint(vc.vcVector.new(*q)) for q in st["points"]]
        for t in st["triangles"]:
            ts.addTriangle(base[t[0]], base[t[1]], base[t[2]])
            ntri += 1
        if st["material"]:
            m = _app().findMaterial(str(st["material"]))
            if m is None:
                problems.append("sets[%d]: material not found: %s (vc_materials lists them)" % (k, st["material"]))
            else:
                ts.Material = m
        if st["crease"] is not None:
            try:
                ts.CreaseAngle = float(st["crease"])
            except Exception:
                pass
        for obj in (ts,):
            for meth in ("update", "setModified"):
                try:
                    getattr(obj, meth)()
                except Exception:
                    pass
    for obj in (f.Geometry, f):
        try:
            obj.setModified()
        except Exception:
            pass
    if a.get("collider"):
        f.Collider = getattr(vf.vcColliderType, str(a["collider"]).upper())
    c.rebuild()
    res = {"component": c.Name, "created": name, "type": "mesh", "sets": len(sets), "triangles": ntri,
           "note": "Triangles are counter-clockwise seen from outside (that side is lit). Textures on such sets are not "
                   "shown by VC even with UVs; see vc_recipes topic 'Own geometry'."}
    if problems:
        res["problems"] = problems
    if a.get("save_reload"):
        res["save_reload"] = _save_reload(c)
        res["component"] = res["save_reload"]["component"]
    else:
        res["hint"] = ("If the mesh disappears after a later rebuild of the component, create it with save_reload=true (the "
                       "geometry then comes from the saved .vcmx).")
    return res


def _save_reload(c):
    """Saves a component as .vcmx and replaces it with the loaded copy (same name and pose). The copy is a new object:
    connections and the attachment to a carrier are not kept and are reported."""
    import os, tempfile
    folder = os.path.join(tempfile.gettempdir(), "VcMcp", "reload")
    os.makedirs(folder, exist_ok=True)
    path = os.path.join(folder, "".join(ch if ch.isalnum() else "_" for ch in c.Name) + ".vcmx")
    name, world = c.Name, vc.vcMatrix.new(c.WorldPositionMatrix)
    lost = sorted(_connected_names(c))
    carriers = _carrier_chain(c)
    c.save("file:///" + path.replace("\\", "/"))
    if not os.path.exists(path):
        raise ValueError("save_reload: the component could not be saved to " + path)
    c.delete()
    nd = _app().loadVCMX("file:///" + path.replace("\\", "/"))
    comp = nd.Component if hasattr(nd, "Component") and nd.Component is not None else nd
    comp.Name = name
    comp.PositionMatrix = world
    comp.update()
    out = {"component": comp.Name, "file": path}
    if lost:
        out["lost_connections"] = lost
        out["warning"] = "The reloaded component is a new object: connect it again (vc_connect) to %s." % ", ".join(lost)
    if carriers:
        out["detached_from"] = carriers[0]
        out["note"] = "It was attached to %s and now stands in the world at the same place (vc_attach to attach it again)." % carriers[0]
    return out


def _pose_spec(p):
    """Pose from {x,y,z,rx,ry,rz}, [x,y,z] or [x,y,z,rx,ry,rz]."""
    if p is None:
        return {}
    if isinstance(p, (list, tuple)):
        keys = ("x", "y", "z", "rx", "ry", "rz")
        return {keys[i]: float(v) for i, v in enumerate(p[:6])}
    return p


def _num(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return None


def _fmt(v):
    return ("%.6f" % v).rstrip("0").rstrip(".") if isinstance(v, float) else str(v)


def primitives(a):
    """Builds many primitives (box, cylinder, sphere, cone, text) with pose, sizes and material into a component in one
    call; groups are transform features that give several primitives a common pose frame (nested groups allowed)."""
    import vcFeatures as vf
    w = _world()
    cname = _need(a, "component")
    c = w.findComponent(cname)
    created_comp = False
    if c is None:
        if a.get("create") is False:
            raise ValueError("Component not found: %s" % cname)
        c = w.createComponent(cname)
        created_comp = True
        if a.get("position") is not None:
            c.PositionMatrix = _matrix(_pose_spec(a["position"]))
    node = _node_of(c, a.get("node"))
    groups = a.get("groups") or []
    prims = a.get("primitives") or []
    if not prims and not groups:
        raise ValueError("primitives is empty: give a list of {type, name, size/radius/height, pose, group, material}.")
    removed = []
    if a.get("clear"):
        for ch in list(node.RootFeature.Children):
            removed.append(ch.Name)
            ch.delete()
    elif a.get("replace"):
        # rebuild by name: features with the names of the given groups/primitives are deleted first
        for n in [g.get("name") for g in groups] + [p.get("name") for p in prims]:
            if not n:
                continue
            try:
                f, _ = _find_feature(c, n, node)
                f.delete()
                removed.append(n)
            except ValueError:
                pass
    default_mat = a.get("material")
    sections = a.get("sections")
    problems = []
    gfeat = {}
    for g in groups:
        gname = _need(g, "name")
        parent = gfeat.get(g.get("parent")) if g.get("parent") else node.RootFeature
        if parent is None:
            raise ValueError("Group %s: parent group %s must be listed before it." % (gname, g.get("parent")))
        if gname in gfeat:
            raise ValueError("Group name used twice: %s" % gname)
        name = _unique_feature_name(c, gname)
        t = parent.create(vf.vcFeatureType.TRANSFORM, name)
        if g.get("expression"):
            expr = str(g["expression"])
        else:
            ps = _pose_spec(g.get("pose"))
            parts = []
            for key, fn in (("x", "Tx"), ("y", "Ty"), ("z", "Tz"), ("rz", "Rz"), ("ry", "Ry"), ("rx", "Rx")):
                v = ps.get(key)
                if v is not None and _num(v) != 0.0:
                    parts.append("%s(%s)" % (fn, _fmt(_num(v)) if _num(v) is not None else v))
            expr = ".".join(parts)
        if expr:
            bad = _check_expression(expr)
            if bad:
                raise ValueError("Group %s expression %r: %s" % (gname, expr, "; ".join(bad)))
            next(p for p in t.Properties if p.Name == "Expression").Value = expr
        gfeat[gname] = t
    kinds = {"box": "BLOCK", "block": "BLOCK", "cube": "BLOCK", "cylinder": "CYLINDER", "sphere": "SPHERE", "cone": "CONE", "text": "TEXT"}
    created = []
    for i, p in enumerate(prims):
        kind = (p.get("type") or "box").lower()
        if kind not in kinds:
            raise ValueError("Primitive %d: type %r; allowed: box, cylinder, sphere, cone, text." % (i + 1, kind))
        parent = node.RootFeature
        if p.get("group"):
            parent = gfeat.get(p["group"])
            if parent is None:
                try:
                    parent, _ = _find_feature(c, p["group"], node)
                except ValueError:
                    raise ValueError("Primitive %d: group %s is not defined in groups." % (i + 1, p["group"])) from None
        name = _unique_feature_name(c, p.get("name") or "%s%d" % (kind.capitalize(), i + 1))
        f = parent.create(getattr(vf.vcFeatureType, kinds[kind]), name)
        props = {}
        shift = [0.0, 0.0, 0.0]
        lying = kind in ("cylinder", "cone") and (p.get("axis") or "z").lower() in ("x", "y")
        anchor = (p.get("anchor") or ("center" if kind == "sphere" or lying else "bottom")).lower()
        if kind in ("box", "block", "cube"):
            size = p.get("size")
            if size is None:
                size = [p.get("length", 100), p.get("width", 100), p.get("height", 100)]
            if not isinstance(size, (list, tuple)):
                size = [size, size, size]
            L, W, H = size[0], size[1], size[2]
            props.update({"Length": L, "Width": W, "Height": H})
            nL, nW, nH = _num(L), _num(W), _num(H)
            if anchor in ("bottom", "center"):
                if None in (nL, nW, nH):
                    problems.append("%s: anchor %s needs numeric sizes; the corner stays at the pose" % (name, anchor))
                else:
                    shift = [-nL / 2, -nW / 2, -nH / 2 if anchor == "center" else 0.0]
            elif anchor != "corner":
                raise ValueError("%s: anchor must be bottom, center or corner." % name)
        elif kind in ("cylinder", "cone", "sphere"):
            r = p.get("radius")
            if r is None and p.get("diameter") is not None:
                d = p["diameter"]
                r = _num(d) / 2 if _num(d) is not None else "(%s)/2" % d
            if kind == "cone":
                props["BottomRadius"] = r if r is not None else 50
                tr = p.get("top_radius")
                if tr is None and p.get("top_diameter") is not None:
                    tr = _num(p["top_diameter"]) / 2
                props["TopRadius"] = tr if tr is not None else 0
            else:
                props["Radius"] = r if r is not None else 50
            if kind != "sphere":
                h = p.get("height", 100)
                props["Height"] = h
                if anchor == "center":
                    if _num(h) is None:
                        problems.append("%s: anchor center needs a numeric height" % name)
                    else:
                        shift = [0.0, 0.0, -_num(h) / 2]
            elif anchor == "bottom" and _num(props["Radius"]) is not None:
                shift = [0.0, 0.0, _num(props["Radius"])]
            n_sec = p.get("sections", sections if sections is not None else 24)
            props["Sections"] = n_sec
        elif kind == "text":
            txt = str(p.get("text", name))
            props["Text"] = txt if txt.startswith('"') else '"%s"' % txt.replace('"', "'")
            if p.get("size") is not None:
                props["Size"] = p["size"]
        for k, v in (p.get("properties") or {}).items():
            props[k] = v
        expr_props = {k: (_fmt(float(v)) if isinstance(v, (int, float)) and not isinstance(v, bool) else v) for k, v in props.items()}
        applied, probs = _set_feature_props(f, expr_props)
        problems += probs
        m = _matrix(_pose_spec(p.get("pose")))
        axis = (p.get("axis") or "z").lower()
        if axis == "x":
            m.rotateRelY(90.0)
        elif axis == "y":
            m.rotateRelX(-90.0)
        elif axis != "z":
            raise ValueError("%s: axis must be x, y or z." % name)
        if any(shift):
            m.translateRel(shift[0], shift[1], shift[2])
        f.PositionMatrix = m
        mat = p.get("material", p.get("color", default_mat))
        if p.get("color") is not None and p.get("opacity") is not None:
            mat = {"color": p["color"], "opacity": p["opacity"]}
        if mat is not None:
            f.Material = _material_for(mat)
        if p.get("collider"):
            f.Collider = getattr(vf.vcColliderType, str(p["collider"]).upper())
        if p.get("visible") is False:
            f.Visible = False
        created.append(name)
    c.rebuild()
    w.LayoutModified = True
    _app().render()
    bb = _box_world(c.WorldPositionMatrix, c.BoundingBox)
    res = {"component": c.Name, "component_created": created_comp, "created": len(created), "primitives": created[:100],
           "groups": list(gfeat)}
    if bb is not None:
        res["world_box_mm"] = {"min": [_r(v) for v in bb[0]], "max": [_r(v) for v in bb[1]]}
    if removed:
        res["removed_before"] = removed[:50]
    if problems:
        res["problems"] = problems[:30]
    return res


def colliders(a):
    """Effective physics colliders of a component's features: what is set, what a parent overrides, clone pitfalls."""
    import vcFeatures as vf
    c = _comp(_need(a, "component"))
    action = (a.get("action") or "list").lower()
    if action == "set":
        f, _ = _find_feature(c, _need(a, "feature"))
        kind = str(_need(a, "collider")).upper()
        if not hasattr(vf.vcColliderType, kind):
            raise ValueError("collider: %s" % [n for n in dir(vf.vcColliderType) if not n.startswith("_")])
        if f.Parent is None:
            raise ValueError("Do not set a collider on the root feature: it overrides every child and cannot be unset.")
        f.Collider = getattr(vf.vcColliderType, kind)
        c.rebuild()
    out, warnings = [], []
    for nd in [c] + _all_nodes(c):
        def walk(f, inherited, under_clone, path):
            try:
                own = str(f.Collider).split(".")[-1]
            except Exception:
                own = None
            kind = type(f).__name__
            clone = under_clone or kind in ("vcLinearCloneFeature", "vcAngularCloneFeature")
            if own:
                e = {"node": nd.Name, "feature": f.Name, "collider": own, "path": path}
                if inherited:
                    e["overridden_by"] = inherited
                    warnings.append("%s: collider %s is overridden by the parent's collider on %s" % (f.Name, own, inherited))
                if own == "BOX" and under_clone:
                    warnings.append("%s: BOX under a clone feature encloses ALL clones in one solid box; add own collider blocks directly under the root instead" % f.Name)
                if f.Parent is None or path == "":
                    warnings.append("%s: a collider on the root wraps everything and cannot be reset" % f.Name)
                out.append(e)
            for ch in f.Children:
                walk(ch, inherited or (f.Name if own else None), clone, (path + "/" if path else "") + ch.Name)
        walk(nd.RootFeature, None, False, "")
    return {"component": c.Name, "colliders": out, "warnings": warnings,
            "note": "Without any collider VC uses the DEFAULT shape of the geometry. Invisible features still collide."}


def component_property(a):
    """Component properties: create (real, int, bool, string, with default, group 'Group::Name', step values, limits), list, delete."""
    c = _comp(_need(a, "component"))
    action = (a.get("action") or "list").lower()
    if action == "list":
        return {"component": c.Name, "properties": [{"name": p.Name, "type": type(p).__name__.replace("vc", ""), "value": str(p.Value),
                                                     "allowed": [str(x) for x in (getattr(p, "AllowedValues", None) or [])][:30]}
                                                    for p in c.Properties]}
    if action == "delete":
        p = next((x for x in c.Properties if x.Name == _need(a, "name")), None)
        if p is None:
            raise ValueError("Property not found: %s" % a["name"])
        p.delete()
        return {"component": c.Name, "deleted": a["name"]}
    if action != "create":
        raise ValueError("action: list, create, delete")
    name = _need(a, "name")
    t = (a.get("type") or "real").upper()
    steps = a.get("step_values")
    if steps is None and a.get("step") is not None and a.get("min") is not None and a.get("max") is not None:
        lo, hi, st = float(a["min"]), float(a["max"]), float(a["step"])
        steps, v = [], lo
        while v <= hi + 1e-9:
            steps.append(v if t != "INT" else int(v))
            v += st
    if steps:
        p = c.Properties.create(getattr(vc.vcStepPropertyType, t), name)
        p.AllowedValues = [type(steps[0])(x) for x in steps] if t != "STRING" else [str(x) for x in steps]
    else:
        p = c.Properties.create(getattr(vc.vcPropertyType, t), name)
    if a.get("default") is not None:
        d = a["default"]
        p.Value = float(d) if t == "REAL" else int(d) if t == "INT" else bool(d) if t == "BOOL" else str(d)
    if a.get("rebuild_on_change", True):
        try:
            p.RebuildOnChange = True
        except Exception:
            pass
    if a.get("group"):
        try:
            p.Group = int(a["group"])
        except Exception:
            pass
    c.rebuild()
    return {"component": c.Name, "created": p.Name, "type": type(p).__name__.replace("vc", ""), "value": str(p.Value),
            "allowed": [str(x) for x in (getattr(p, "AllowedValues", None) or [])][:40],
            "note": "Use the name in feature expressions, e.g. Tx((%s-1200)/2) or a Length of '%s'." % (name, name)}


def _prop_owner(key):
    """Owner of properties: "Component" or "Component/Behavior" (a component whose name contains '/' wins)."""
    w = _world()
    c = w.findComponent(key) or next((x for x in w.Components if x.Name.lower() == key.lower()), None)
    if c is not None:
        return c, c.Name
    if "/" in key:
        cn, bn = key.rsplit("/", 1)
        c = _comp(cn)
        b = c.findBehavior(bn)
        if b is None:
            raise ValueError("Behavior not found in %s: %s. Behaviors: %s" % (c.Name, bn, [x.Name for x in c.Behaviors][:30]))
        return b, "%s/%s" % (c.Name, b.Name)
    return _comp(key), key


def _prop_type(p):
    return type(p).__name__.replace("vc", "", 1).replace("Property", "")


def _prop_lookup(owner, name):
    p = _find_prop(owner, name)
    if p is None:
        import difflib
        names = [x.Name for x in owner.Properties]
        close = difflib.get_close_matches(name, names, 3, 0.5) or [n for n in names if name.lower() in n.lower()][:3]
        raise ValueError("no property '%s'%s" % (name, (" (did you mean %s?)" % ", ".join(close)) if close else ""))
    return p


def props(a):
    """Reads and writes several properties of several components (or behaviors) in one call."""
    read = a.get("read") or {}
    write = a.get("write") or {}
    if not read and not write:
        raise ValueError("Give read {\"Component\": [\"Prop\", ...]} and/or write {\"Component\": {\"Prop\": value}}.")
    out, errors = {}, 0
    # changing ports of some catalog models (Ports, EqualPortSpacing...) re-creates their interfaces, and the
    # connections are gone without a message: compare them before and after the writes
    watched = {}
    for key in write:
        try:
            owner, _ = _prop_owner(key)
            c = owner if hasattr(owner, "getBehaviors") else getattr(owner, "Component", None)
            if c is not None and c.Name not in watched:
                watched[c.Name] = (c, _connection_map(c))
        except Exception:
            pass
    for key, values in write.items():
        owner, label = _prop_owner(key)
        res = out.setdefault(label, {})
        for name, value in (values or {}).items():
            try:
                p = _prop_lookup(owner, name)
                old = _val(p.Value)
                _set_value(p, value)
                res[name] = {"value": _val(p.Value), "previous": old, "type": _prop_type(p)}
            except Exception as ex:
                errors += 1
                res[name] = {"error": str(ex)}
    for key, names in read.items():
        owner, label = _prop_owner(key)
        res = out.setdefault(label, {})
        if names in (None, "*", []) or names == ["*"]:
            names = [p.Name for p in owner.Properties]
        elif isinstance(names, str):
            names = [names]
        for name in names:
            if name in res:
                continue
            try:
                p = _prop_lookup(owner, name)
                res[name] = {"value": _val(p.Value), "type": _prop_type(p)}
            except Exception as ex:
                errors += 1
                res[name] = {"error": str(ex)}
    r = {"properties": out}
    if errors:
        r["errors"] = errors
    if write:
        r["note"] = "Not undoable with vc_undo; 'previous' holds the old values to write back."
        lost = _lost_connections(watched)
        if lost:
            r["lost_connections"] = lost
            r["warning"] = ("These writes dropped interface connections (the component re-created its interfaces): %s. "
                            "Connect them again with vc_connect (component_a = upstream, interface_a / interface_b) and check "
                            "with vc_list_interfaces." % "; ".join("%s.%s - %s" % (x["component"], x["interface"], x["was_connected_to"])
                                                                   for x in lost))
    return r


def _connection_map(c):
    """{interface name: set of connected component names} of a component, only connected interfaces."""
    out = {}
    for i in _interfaces(c):
        try:
            if isinstance(i, vb.vcOneToManyInterface):
                names = set(x.Name for x in i.ConnectedComponents)
            else:
                names = set([i.ConnectedComponent.Name]) if i.ConnectedComponent is not None else set()
        except Exception:
            names = set()
        if names:
            out.setdefault(i.Name, set()).update(names)
    return out


def _lost_connections(watched):
    """Connections of the watched components {name: (component, map before)} that are gone now."""
    if not watched:
        return []
    _sim_update()
    lost = []
    for name, (c, before) in watched.items():
        try:
            after = _connection_map(c)
        except Exception:
            continue
        everywhere = set()
        for v in after.values():
            everywhere.update(v)
        for iname in sorted(before):
            for other in sorted(before[iname]):
                if other not in after.get(iname, set()) and other not in everywhere:
                    lost.append({"component": name, "interface": iname, "was_connected_to": other})
    return lost


def _pose_target(spec):
    """World matrix of "Component", "Component/Node", "Component/Frame" (frame feature), "Robot/flange" or "Robot/TOOL[1]"."""
    spec = str(spec)
    w = _world()
    c = w.findComponent(spec)
    if c is not None or "/" not in spec:
        c = c or _comp(spec)
        return vc.vcMatrix.new(c.WorldPositionMatrix), c.Name
    cn, rest = spec.split("/", 1)
    c = _comp(cn)
    ctrl = next((b for b in c.Behaviors if "ROBOT_CONTROLLER" in str(b.Type)), None)
    if ctrl is not None and ctrl.FlangeNode is not None:
        if rest.lower() == "flange":
            return vc.vcMatrix.new(ctrl.FlangeNode.WorldPositionMatrix), "%s/flange" % c.Name
        t = next((x for x in ctrl.Tools if x.Name.lower() == rest.lower()), None)
        if t is not None:
            base = t.Node.WorldPositionMatrix if getattr(t, "Node", None) is not None else ctrl.FlangeNode.WorldPositionMatrix
            return base * t.PositionMatrix, "%s/%s" % (c.Name, t.Name)
    n = c.findNode(rest)
    if n is not None:
        return vc.vcMatrix.new(n.WorldPositionMatrix), "%s/%s" % (c.Name, n.Name)
    for node in _all_nodes(c):
        f = node.findFeature(rest) if hasattr(node, "findFeature") else None
        if f is not None and hasattr(f, "NodePositionMatrix"):
            return node.WorldPositionMatrix * f.NodePositionMatrix, "%s/%s" % (c.Name, f.Name)
    nodes = [x.Name for x in _all_nodes(c)][:20]
    tools = ("Robot: 'flange', tool frames %s. " % [x.Name for x in ctrl.Tools][:5]) if ctrl is not None else ""
    raise ValueError("'%s' not found in %s: give a node, a frame feature%s. %sNodes: %s" % (
        rest, c.Name, ", 'flange' or a tool frame" if ctrl is not None else "", tools, nodes))


def relpose(a):
    """Pose of B relative to A (B expressed in A's coordinate system), plus both world poses."""
    _sim_update()
    ma, na = _pose_target(_need(a, "a"))
    mb, nb = _pose_target(_need(a, "b"))
    inv = vc.vcMatrix.new(ma)
    inv.invert()
    rel = inv * mb
    p = rel.P
    return {"a": na, "b": nb, "b_in_a": _pose(rel), "distance_mm": _r((p.X ** 2 + p.Y ** 2 + p.Z ** 2) ** 0.5),
            "a_world": _pose(ma), "b_world": _pose(mb),
            "note": "b_in_a: x/y/z in mm and rx/ry/rz in degrees (VC's WPR) of B in A's coordinate system; "
                    "vc_set_transform and mat(x, y, z, rx, ry, rz) use the same convention."}


def link(a):
    """Creates or changes a link (moving node) with a joint: rotational or translational, axis, offset at the pivot (an
    expression, so the pivot can follow size properties), limits, a servo controller for jogging, and features moved into it."""
    import vcBehaviors as vb
    c = _comp(_need(a, "component"))
    action = (a.get("action") or "create").lower()
    if action == "create":
        parent = _node_of(c, a.get("parent"))
        name = _need(a, "name")
        l = parent.createLink(name)
    elif action == "set":
        l = _node_of(c, _need(a, "name"))
    else:
        raise ValueError("action: create, set")
    jtype = (a.get("type") or ("rotational" if action == "create" else None))
    if jtype:
        idx = {"fixed": 0, "rotational": 1, "translational": 2}[jtype.lower()]
        next(p for p in l.Properties if p.Name == "JointType").Value = idx
    if a.get("offset") is not None:
        off = a["offset"]
        text = off if isinstance(off, str) else "Tx(%g).Ty(%g).Tz(%g).Rz(%g).Ry(%g).Rx(%g)" % (
            float(off.get("x", 0)), float(off.get("y", 0)), float(off.get("z", 0)),
            float(off.get("rz", 0)), float(off.get("ry", 0)), float(off.get("rx", 0)))
        bad = _check_expression(text)
        if bad:
            raise ValueError("offset %r: %s" % (text, "; ".join(bad)))
        next(p for p in l.Properties if p.Name == "Offset").Value = text
    dof = l.Dof
    info = {"component": c.Name, "link": l.Name, "parent": l.Parent.Name if l.Parent is not None else None}
    if dof is not None:
        def dp(n):
            return next((p for p in dof.Properties if p.Name == n), None)
        # vcDof attributes have no setter: set the expression properties as strings
        for key, prop in (("min", "MinLimit"), ("max", "MaxLimit")):
            if a.get(key) is not None:
                dp(prop).Value = str(a[key])
        if a.get("axis"):
            ax = dp("AxisType")
            allowed = [str(v) for v in (getattr(ax, "AllowedValues", None) or [])]
            want = str(a["axis"]).upper()
            hit = next((v for v in (getattr(ax, "AllowedValues", None) or []) if want in str(v[1] if isinstance(v, tuple) else v).upper()), None)
            if hit is not None:
                ax.Value = hit[0] if isinstance(hit, tuple) else hit
            else:
                info["axis_note"] = "axis values: %s" % allowed
        if a.get("joint_name"):
            dp("Name").Value = str(a["joint_name"])
        ctrl_name = a.get("controller") if a.get("controller") is not None else (c.Name + "Servo" if action == "create" else None)
        if ctrl_name:
            ctrl = c.findBehavior(ctrl_name) or c.createBehavior(vb.vcBehaviorType.SERVO_CONTROLLER, ctrl_name)
            dp("Controller").Value = ctrl
            info["controller"] = ctrl.Name
        info["joint"] = {p.Name: str(p.Value) for p in dof.Properties if p.Name in ("Name", "MinLimit", "MaxLimit", "AxisType", "InitialValue")}
    moved = []
    for fname in a.get("move_features") or []:
        f, _ = _find_feature(c, fname)
        l.RootFeature.attachChild(f)
        moved.append(fname)
    if moved:
        info["moved_features"] = moved
        info["note"] = "Features keep their position relative to the node; after moving them into a link with an offset, " \
                       "compensate the offset in their own transform if they jump."
    c.rebuild()
    return info


# ---------------------------------------------------------------- Transactions for vc_run_python (component level)

def snapshot_components(a):
    """Saves the named components to temporary files before a risky vc_run_python call."""
    import builtins, os, tempfile
    snaps = []
    folder = os.path.join(tempfile.gettempdir(), "VcMcp", "transaction")
    os.makedirs(folder, exist_ok=True)
    for n in a.get("components") or []:
        c = _comp(n)
        path = os.path.join(folder, "%s_%d.vcmx" % ("".join(ch if ch.isalnum() else "_" for ch in c.Name), len(snaps)))
        c.save("file:///" + path.replace("\\", "/"))
        snaps.append({"name": c.Name, "file": path, "pose": _pose(c.PositionMatrix), "obj": c})
    builtins._vcmcp_transaction = snaps
    return {"saved": [s["name"] for s in snaps]}


def restore_components(a):
    """Puts the components saved by snapshot_components back (after an error)."""
    import builtins, os
    snaps = getattr(builtins, "_vcmcp_transaction", None) or []
    restored = []
    if a.get("restore", True):
        for s in snaps:
            # the code may have renamed it: delete the original object, whatever its name is now
            old = s.get("obj")
            try:
                if old is None or not old.IsValid:
                    old = _world().findComponent(s["name"])
            except Exception:
                old = _world().findComponent(s["name"])
            if old is not None:
                old.delete()
            node = _app().loadVCMX("file:///" + s["file"].replace("\\", "/"))
            comp = node.Component if hasattr(node, "Component") and node.Component is not None else node
            comp.Name = s["name"]
            comp.PositionMatrix = _matrix(s["pose"])
            comp.update()
            restored.append(s["name"])
    for s in snaps:
        try:
            os.remove(s["file"])
        except Exception:
            pass
    builtins._vcmcp_transaction = None
    return {"restored": restored}


# ---------------------------------------------------------------- Mesh cutting and parametric stretching

def _geometry_features(c, node=None):
    for nd in ([node] if node is not None else [c] + _all_nodes(c)):
        for f in _all_features(nd.RootFeature):
            if type(f).__name__ == "vcGeometryFeature":
                yield f, nd


def _feature_to_node(f):
    try:
        return f.NodePositionMatrix
    except Exception:
        return vc.vcMatrix.new()


def _cut_feature(c, f, axis, coord):
    """Cuts the triangle sets of geometry feature f at the plane <axis> = coord (component coordinates of its node).
    Returns the new features [negative side, positive side]; the original is deleted. Material and crease are kept."""
    import vcFeatures as vf
    import vcGeometry as vg
    k = "xyz".index(axis)
    m = _feature_to_node(f)
    sets = [s for s in f.Geometry.GeometrySets if type(s).__name__ == "vcTriangleSet"]
    if not sets:
        return [f]
    parent = f.Parent
    pieces = {}
    for side in (-1, 1):
        nf = parent.create(vf.vcFeatureType.GEOMETRY, _unique_feature_name(c, "%s_%s" % (f.Name, "neg" if side < 0 else "pos")))
        try:
            nf.PositionMatrix = f.PositionMatrix
        except Exception:
            pass
        pieces[side] = nf
    counts = {-1: 0, 1: 0}
    for s in sets:
        pts = [m * p for p in s.Points]                       # node coordinates
        local = list(s.Points)
        idx = list(s.TriangleIndices)
        out = {}
        for side in (-1, 1):
            ts = pieces[side].Geometry.createGeometrySet(vg.vcGeometrySetType.TRIANGLE_SET)
            try:
                ts.Material = s.Material
                ts.CreaseAngle = s.CreaseAngle
            except Exception:
                pass
            out[side] = ts

        def coordv(p):
            return (p.X, p.Y, p.Z)[k] - coord

        def lerp(i, j):
            di, dj = coordv(pts[i]), coordv(pts[j])
            t = di / (di - dj)
            a_, b_ = local[i], local[j]
            return vc.vcVector.new(a_.X + (b_.X - a_.X) * t, a_.Y + (b_.Y - a_.Y) * t, a_.Z + (b_.Z - a_.Z) * t)

        for t in range(0, len(idx) - 2, 3):
            tri = idx[t:t + 3]
            ds = [coordv(pts[i]) for i in tri]
            for side in (-1, 1):
                # Sutherland-Hodgman: keep the part of the triangle on this side of the plane
                poly = []
                for q in range(3):
                    i, j = tri[q], tri[(q + 1) % 3]
                    di, dj = ds[q] * side, ds[(q + 1) % 3] * side
                    if di >= 0:
                        poly.append(local[i])
                    if (di >= 0) != (dj >= 0) and abs(ds[q] - ds[(q + 1) % 3]) > 1e-12:
                        poly.append(lerp(i, j))
                if len(poly) >= 3:
                    ts = out[side]
                    base = [ts.addPoint(p) for p in poly]
                    for q in range(1, len(base) - 1):
                        ts.addTriangle(base[0], base[q], base[q + 1])
                        counts[side] += 1
        for side in (-1, 1):
            try:
                out[side].update()
            except Exception:
                pass
    f.delete()
    result = []
    for side in (-1, 1):
        if counts[side] == 0:
            pieces[side].delete()
        else:
            result.append(pieces[side])
    return result


def _extent(f, axis):
    k = "xyz".index(axis)
    m = _feature_to_node(f)
    lo, hi = 1e18, -1e18
    for s in f.Geometry.GeometrySets:
        try:
            b = s.BoundingBox
        except Exception:
            continue
        box = _box_world(m, b)
        if box is None:
            continue
        lo, hi = min(lo, box[0][k]), max(hi, box[1][k])
    return (lo, hi) if lo < hi else None


def mesh_cut(a):
    """Cuts geometry features of a component at planes perpendicular to an axis (component coordinates)."""
    c = _comp(_need(a, "component"))
    axis = (a.get("axis") or "x").lower()
    planes = sorted(float(v) for v in _need(a, "at"))
    names = a.get("features")
    min_len = float(a.get("min_length_mm") or 0)
    done = []
    for f, nd in list(_geometry_features(c)):
        if names and f.Name not in names:
            continue
        ext = _extent(f, axis)
        if ext is None or ext[1] - ext[0] < min_len:
            continue
        parts = [f]
        for pl in planes:
            nxt = []
            for p in parts:
                e = _extent(p, axis)
                if e is not None and e[0] + 0.01 < pl < e[1] - 0.01:
                    nxt.extend(_cut_feature(c, p, axis, pl))
                else:
                    nxt.append(p)
            parts = nxt
        if len(parts) > 1:
            done.append({"feature": f.Name if f.IsValid else "(cut)", "pieces": [p.Name for p in parts]})
    c.rebuild()
    return {"component": c.Name, "axis": axis, "planes": planes, "cut": done, "cut_count": len(done)}


def parametrize_stretch(a):
    """Piecewise linear stretching of an imported component along one axis, driven by a property: a fixed middle zone
    (e.g. a logo stays undistorted), a narrow band on each side where all length change happens, and outer zones that move
    rigidly by +/- delta/2. Long meshes crossing zone borders are cut there; small parts move rigidly with their zone."""
    import vcFeatures as vf
    c = _comp(_need(a, "component"))
    axis = (a.get("axis") or "x").lower()
    k = "xyz".index(axis)
    prop = _need(a, "property")
    node = _node_of(c, a.get("node"))                     # default: the root node only (links move on their own)
    if a.get("collapse", True):
        # primitive features (blocks, cylinders ...) become meshes so that they can be cut and stretched
        for f in list(node.RootFeature.Children):
            if type(f).__name__ not in ("vcGeometryFeature", "vcTransformFeature", "vcFrameFeature"):
                try:
                    f.collapse()
                except Exception:
                    pass
        c.rebuild()
    feats = list(_geometry_features(c, node))
    if not feats:
        raise ValueError("'%s' has no geometry features (import CAD first)." % c.Name)
    exts = [e for e in (_extent(f, axis) for f, _ in feats) if e]
    lo, hi = min(e[0] for e in exts), max(e[1] for e in exts)
    center = float(a.get("center")) if a.get("center") is not None else (lo + hi) / 2.0
    default = float(a.get("default") or round(hi - lo))
    fixed_half = float(a.get("fixed_half") if a.get("fixed_half") is not None else (hi - lo) * 0.15)
    band = float(a.get("band") if a.get("band") is not None else 50)
    long_thr = float(a.get("long_threshold") if a.get("long_threshold") is not None else 2 * band)
    if not any(p.Name == prop for p in c.Properties):
        component_property({"component": c.Name, "action": "create", "name": prop, "type": "real", "default": default,
                            "min": a.get("min"), "max": a.get("max"), "step": a.get("step")})
    borders = [center - fixed_half - band, center - fixed_half, center + fixed_half, center + fixed_half + band]
    # 1. cut long meshes at the zone borders
    cut = mesh_cut({"component": c.Name, "axis": axis, "at": borders, "min_length_mm": long_thr,
                    "features": [f.Name for f, _ in feats]})
    d = "((%s)-%g)" % (prop, default)                       # delta expression
    T = "T" + axis
    S = "S" + axis
    groups = {}
    for f, nd in list(_geometry_features(c, node)):
        e = _extent(f, axis)
        if e is None:
            continue
        mid = (e[0] + e[1]) / 2.0
        u = mid - center
        au = abs(u)
        sgn = 1 if u >= 0 else -1
        if au <= fixed_half + 0.01:
            expr, zone = None, "fixed"
        elif au >= fixed_half + band - 0.01:
            expr, zone = "%s(%s*%s/2)" % (T, "" if sgn > 0 else "-", d), "outer%+d" % sgn
            expr = expr.replace("(*", "(").replace("(-*", "(-")
        else:
            inner = center + sgn * fixed_half
            if e[1] - e[0] > band * 0.5:
                # a piece of a long mesh inside the band: stretch it from the inner border
                expr = "%s(%g).%s((%g+%s/2)/%g).%s(%g)" % (T, inner, S, band, d, band, T, -inner)
                zone = "band%+d(stretch)" % sgn
            else:
                expr = "%s(%s%s/2*%g)" % (T, "" if sgn > 0 else "-", d, (au - fixed_half) / band)
                zone = "band%+d(shift)" % sgn
        groups.setdefault(zone, []).append(f.Name)
        if expr:
            bad = _check_expression(expr)
            if bad:
                raise ValueError("internal expression %s: %s" % (expr, bad))
            t = f.Parent.create(vf.vcFeatureType.TRANSFORM, _unique_feature_name(c, "Stretch_" + f.Name))
            next(p for p in t.Properties if p.Name == "Expression").Value = expr
            t.attachChild(f)
    c.rebuild()
    return {"component": c.Name, "axis": axis, "property": prop, "default": default, "center": _r(center),
            "zones": {"fixed_half": fixed_half, "band": band, "borders": [_r(b) for b in borders]},
            "cut": cut["cut_count"], "groups": {z: len(v) for z, v in groups.items()},
            "test": "vc_set_property component=%s property=%s value=%g and vc_screenshot; the fixed zone must not change." % (c.Name, prop, default + 300)}


# ---------------------------------------------------------------- Physics: settings, statistics, recorder

def _physics_entities(filt=None):
    out = []
    for c in _world().Components:
        if filt and filt.lower() not in c.Name.lower():
            continue
        for b in c.Behaviors if hasattr(c, "Behaviors") else []:
            # Python sees physics entities as plain vcBehavior; they are recognised by their 'Physics Type' property
            if any(p.Name == "Physics Type" for p in b.Properties):
                out.append((c, b))
    return out


def physics_settings(a):
    """Physics settings: time step (VC 5.2: vcSimulation.PhysicsTimeStep), real-time mode, and the material values of
    physics entities (friction, restitution, damping, density), optionally set for all entities matching a filter."""
    sim = vc.getSimulation()
    res = {}
    step = getattr(sim, "PhysicsTimeStep", None)
    if a.get("time_step_s") is not None:
        if step is None:
            res["time_step_note"] = "This VC version does not expose the physics time step to Python (VC 5.2 does: PhysicsTimeStep)."
        else:
            sim.PhysicsTimeStep = float(a["time_step_s"])
            step = sim.PhysicsTimeStep
    res["time_step_s"] = step
    res["real_time_mode"] = getattr(sim, "RealTimeMode", None)
    ents = _physics_entities(a.get("filter"))
    values = {}
    changed = 0
    setp = a.get("set") or {}
    for c, b in ents:
        for p in b.Properties:
            if setp and p.Name in setp:
                try:
                    p.Value = type(p.Value)(setp[p.Name])
                    changed += 1
                except Exception:
                    pass
            if isinstance(p.Value, (int, float)) and not isinstance(p.Value, bool):
                values.setdefault(p.Name, []).append(float(p.Value))
    res["entities"] = len(ents)
    res["values"] = {k: {"min": _r(min(v)), "max": _r(max(v)), "mean": _r(sum(v) / len(v))} for k, v in values.items()}
    if setp:
        res["changed_values"] = changed
    res["notes"] = ["Friction combines BOTH contact partners; identical values on all parts make them move as one block - vary slightly.",
                    "The combine mode of friction/restitution is not exposed by VC's API."]
    return res


def _pose_of(c):
    p = c.WorldPositionMatrix.P
    w = c.WorldPositionMatrix.WPR
    return [p.X, p.Y, p.Z, w.X, w.Y, w.Z]


def physics_stats(a):
    """Statistics of physics bodies: snapshot (store poses), compare (movement since the snapshot: median/p90/max),
    volume (how many are outside a box local to a component), fill (height grid of the bodies inside that box)."""
    import builtins
    action = (a.get("action") or "compare").lower()
    filt = a.get("filter")
    comps = [c for c, _ in _physics_entities(filt)]
    seen, bodies = set(), []
    for c in comps:
        if c.Name not in seen:
            seen.add(c.Name)
            bodies.append(c)
    store = getattr(builtins, "_vcmcp_physics_snapshot", None)
    t = vc.getSimulation().SimTime
    if action == "snapshot":
        builtins._vcmcp_physics_snapshot = {"t": t, "poses": {c.Name: _pose_of(c) for c in bodies}}
        return {"bodies": len(bodies), "time_s": _r(t), "note": "Run the simulation (vc_simulation_run), then action=compare."}
    res = {"bodies": len(bodies), "time_s": _r(t)}
    if action == "compare":
        if not store:
            raise ValueError("No snapshot: call action=snapshot first.")
        moves, rots = [], []
        for c in bodies:
            p0 = store["poses"].get(c.Name)
            if p0 is None:
                continue
            p1 = _pose_of(c)
            moves.append(((p1[0] - p0[0]) ** 2 + (p1[1] - p0[1]) ** 2 + (p1[2] - p0[2]) ** 2) ** 0.5)
            rots.append(max(abs(((p1[i] - p0[i]) + 180) % 360 - 180) for i in (3, 4, 5)))
        if moves:
            s = sorted(moves)
            res["window_s"] = _r(t - store["t"])
            res["movement_mm"] = {"median": _r(s[len(s) // 2]), "p90": _r(s[int(len(s) * 0.9) - 1 if len(s) > 1 else 0]), "max": _r(s[-1])}
            res["rotation_deg_max"] = _r(max(rots))
            res["at_rest"] = s[len(s) // 2] < float(a.get("rest_mm") or 0.5)
        return res
    if action in ("volume", "fill"):
        box = _comp(_need(a, "volume_component"))
        lo = [float(v) for v in _need(a, "min")]
        hi = [float(v) for v in _need(a, "max")]
        inv = box.WorldPositionMatrix
        inv.invert()
        inside, outside = [], []
        for c in bodies:
            p = inv * c.WorldPositionMatrix.P
            (inside if all(lo[i] <= (p.X, p.Y, p.Z)[i] <= hi[i] for i in range(3)) else outside).append((c, p))
        res["inside"] = len(inside)
        res["outside"] = len(outside)
        res["outside_names"] = [c.Name for c, _ in outside[:20]]
        if action == "fill":
            n = int(a.get("grid") or 4)
            cells = {}
            for c, p in inside:
                i = min(n - 1, int((p.X - lo[0]) / max(1e-6, hi[0] - lo[0]) * n))
                j = min(n - 1, int((p.Y - lo[1]) / max(1e-6, hi[1] - lo[1]) * n))
                top = c.BoundingBox.HalfDiagonal.Z + p.Z
                cells[(i, j)] = max(cells.get((i, j), lo[2]), top)
            hs = sorted(v - lo[2] for v in cells.values())
            if hs:
                res["fill_height_mm"] = {"median": _r(hs[len(hs) // 2]), "min": _r(hs[0]), "max": _r(hs[-1]), "cells": len(hs), "grid": n}
        return res
    raise ValueError("action: snapshot, compare, volume, fill")


_RECORDER_SCRIPT = '''import vcCore as vc, builtins
comp = vc.getComponent()
async def OnRun():
    cfg = getattr(builtins, "_vcmcp_rec_cfg", None)
    if not cfg:
        return
    world = vc.getWorld()
    names = cfg["names"]
    frame = world.findComponent(cfg["frame"]) if cfg.get("frame") else None
    data = builtins._vcmcp_rec_data
    sim = vc.getSimulation()
    while True:
        inv = None
        if frame is not None:
            inv = frame.WorldPositionMatrix
            inv.invert()
        row = [round(sim.SimTime, 5)]
        for n in names:
            c = world.findComponent(n)
            if c is None:
                row += [None] * 6
                continue
            m = c.WorldPositionMatrix if inv is None else inv * c.WorldPositionMatrix
            row += [round(m.P.X, 3), round(m.P.Y, 3), round(m.P.Z, 3), round(m.WPR.X, 3), round(m.WPR.Y, 3), round(m.WPR.Z, 3)]
        data.append(row)
        await vc.delay(cfg["interval"])
'''


def recorder(a):
    """Records poses of components in SIMULATION time inside VC (a temporary script component samples every interval_s),
    so measurements are exact even when the outside view lags behind (40-60 ms)."""
    import builtins
    import vcBehaviors as vb
    import vcFeatures as vf
    w = _world()
    action = (a.get("action") or "status").lower()
    rec = w.findComponent("__MCP_Recorder")
    if action == "start":
        names = list(a.get("components") or [])
        if a.get("name_filter"):
            names += [c.Name for c in w.Components if a["name_filter"].lower() in c.Name.lower() and c.Name not in names]
        if not names:
            raise ValueError("Give components or name_filter.")
        builtins._vcmcp_rec_cfg = {"names": names, "interval": float(a.get("interval_s") or 0.01), "frame": a.get("frame")}
        builtins._vcmcp_rec_data = []
        if rec is None:
            rec = w.createComponent("__MCP_Recorder")
            s = rec.createBehavior(vb.vcBehaviorType.PYTHON_SCRIPT, "Recorder")
            s.Script = _RECORDER_SCRIPT
            try:
                rec.getProperty("BOM").Value = False
            except Exception:
                pass
        return {"recording": names[:50], "components": len(names), "interval_s": builtins._vcmcp_rec_cfg["interval"],
                "note": "Starts with the next simulation run (vc_simulation_run reset=true); then action=stop."}
    data = getattr(builtins, "_vcmcp_rec_data", [])
    cfg = getattr(builtins, "_vcmcp_rec_cfg", None) or {}
    if action == "status":
        return {"active": rec is not None, "samples": len(data), "components": len(cfg.get("names", []))}
    if action == "stop":
        # deleting at t > 0 would come back with the next reset (VC restores the state of the run start)
        if rec is not None and vc.getSimulation().SimTime <= 0:
            rec.delete()
        names = cfg.get("names", [])
        cols = ["t"] + ["%s.%s" % (n, k) for n in names for k in ("x", "y", "z", "rx", "ry", "rz")]
        res = {"samples": len(data), "columns": cols[:13] + (["..."] if len(cols) > 13 else []), "frame": cfg.get("frame") or "world"}
        path = a.get("csv_path")
        if path:
            import csv
            with open(path, "w", newline="", encoding="utf-8") as fh:
                wr = csv.writer(fh)
                wr.writerow(cols)
                wr.writerows(data)
            res["csv"] = path
        else:
            res["data"] = data[: int(a.get("max_rows") or 200)]
        if len(data) >= 3 and names:
            # speed and acceleration of the first component from the exact simulation times
            sp = []
            for r0, r1 in zip(data, data[1:]):
                dt = r1[0] - r0[0]
                if dt > 0 and r0[1] is not None and r1[1] is not None:
                    sp.append((r1[0], ((r1[1] - r0[1]) ** 2 + (r1[2] - r0[2]) ** 2 + (r1[3] - r0[3]) ** 2) ** 0.5 / dt))
            if sp:
                # p95 instead of max: a reset or teleport between two samples gives one absurd value
                vs = sorted(v for _, v in sp)
                res["first_component_speed_mm_s"] = {"median": _r(vs[len(vs) // 2]), "p95": _r(vs[int(len(vs) * 0.95) - 1 if len(vs) > 1 else 0]),
                                                     "last": _r(sp[-1][1])}
        builtins._vcmcp_rec_data = []
        builtins._vcmcp_rec_cfg = None
        return res
    raise ValueError("action: start, status, stop")


def scatter(a):
    """Clones a template component many times: in a volume (random) or a grid, with random rotations and property ranges."""
    import random
    w = _world()
    tpl = _comp(_need(a, "template"))
    rnd = random.Random(a.get("seed") if a.get("seed") is not None else 1)
    grid = a.get("grid")
    vol = a.get("volume")
    poses = []
    if grid:
        n = [int(v) for v in grid.get("count", [2, 2, 1])]
        st = [float(v) for v in grid.get("step", [100, 100, 100])]
        o = [float(v) for v in grid.get("origin", [0, 0, 0])]
        for k in range(n[2]):
            for j in range(n[1]):
                for i in range(n[0]):
                    poses.append([o[0] + i * st[0], o[1] + j * st[1], o[2] + k * st[2]])
    elif vol:
        lo, hi = [float(v) for v in vol["min"]], [float(v) for v in vol["max"]]
        for _ in range(int(_need(a, "count"))):
            poses.append([rnd.uniform(lo[i], hi[i]) for i in range(3)])
    else:
        raise ValueError("Give grid {count, step, origin} or volume {min, max} with count.")
    rot = a.get("rotation_ranges") or {}
    pr = a.get("property_ranges") or {}
    prefix = a.get("name_prefix") or tpl.Name
    created = []
    for idx, p in enumerate(poses):
        c = tpl.clone(False)
        c.Name = "%s_%03d" % (prefix, idx + 1)
        pose = {"x": p[0], "y": p[1], "z": p[2]}
        for key in ("rx", "ry", "rz"):
            if key in rot:
                pose[key] = rnd.uniform(float(rot[key][0]), float(rot[key][1]))
        c.PositionMatrix = _matrix(pose)
        for name, rng in pr.items():
            owner, pname = c, name
            if "." in name:
                bname, pname = name.split(".", 1)
                owner = c.findBehavior(bname)
            prop = next((x for x in owner.Properties if x.Name == pname), None) if owner is not None else None
            if prop is not None:
                v = rnd.uniform(float(rng[0]), float(rng[1]))
                prop.Value = int(v) if isinstance(prop.Value, int) and not isinstance(prop.Value, bool) else v
        created.append(c.Name)
    w.LayoutModified = True
    return {"template": tpl.Name, "created": len(created), "first": created[:5], "last": created[-1] if created else None,
            "note": "The template stays where it is; delete or move it if it should not take part."}


# ---------------------------------------------------------------- Palletizing

def palletize(a):
    """Turns a process (e.g. an Inline Process on the pallet conveyor) into a palletizing station: TransportIn takes the
    pallet, TransportPatternIn collects the parts in a grid (count x step, centred on the pallet), AttachProduct puts
    them onto the pallet, TransportOut passes the loaded pallet on. The parts come by transport links (robot)."""
    import vcExecutor as vx
    c = _comp(_need(a, "component"))
    if a.get("verify"):
        return _palletize_verify(a, c)
    ex = next((b for b in c.Behaviors if "PROCESS_EXECUTOR" in str(b.Type)), None)
    if ex is None or not list(ex.Processes):
        raise ValueError("'%s' has no process. Use an 'Inline Process' (Flow Components) on the pallet conveyor." % c.Name)
    p = next((x for x in ex.Processes if x.Name == a.get("process")), None) if a.get("process") else ex.Processes[0]
    if p is None:
        raise ValueError("Process not found: %s. Available: %s" % (a.get("process"), [x.Name for x in ex.Processes]))
    count = [int(v) for v in (a.get("pattern") or [3, 2, 1])]
    size = [float(v) for v in _need(a, "part_size_mm")]
    gap = float(a.get("gap_mm") if a.get("gap_mm") is not None else 10)
    step = [size[0] + gap, size[1] + gap, size[2]]
    base_z = float(a.get("pallet_height_mm") if a.get("pallet_height_mm") is not None else 144)
    pallet = a.get("pallet_variable") or "pallet"
    parts = a.get("parts_variable") or "parts"

    def prop(s, name):
        return next((x for x in s.Properties if x.Name == name), None)

    stmts = list(p.Statements)
    tin = next((s for s in stmts if type(s).__name__ == "vcTransportInStatement"), None)
    tout = next((s for s in reversed(stmts) if type(s).__name__ == "vcTransportOutStatement"), None)
    if tin is None or tout is None:
        raise ValueError("Process '%s' needs a TransportIn and a TransportOut." % p.Name)
    removed = []
    for s in stmts:
        n = type(s).__name__
        # the TransportIn per position of an earlier orient/rotations call ("parts_1", "parts_2", ...)
        own_in = n == "vcTransportInStatement" and s is not tin and str(_prop_value(s, "ProductVariableName") or "").startswith(parts + "_")
        if own_in or n in ("vcTransportPatternInStatement", "vcAttachProductStatement") or (n == "vcDelayStatement" and a.get("keep_delay") is not True):
            removed.append(n.replace("vc", "").replace("Statement", ""))
            s.delete()
    prop(tin, "ProductVariableName").Value = pallet
    prop(tout, "ProductVariableName").Value = pallet
    # the pallet arrives on the conveyor the station is plugged into
    source = a.get("pallet_source")
    if source is None:
        plugged, _ = _in_connected(c)
        source = "From Container" if plugged else None
    if source and prop(tin, "Source") is not None:
        prop(tin, "Source").Value = source
    idx = list(p.Statements).index(tin) + 1
    # keep the 'Busy' statistics state right after TransportIn in front of the pattern
    nxt = list(p.Statements)[idx] if idx < len(list(p.Statements)) else None
    if nxt is not None and type(nxt).__name__ == "vcSetStatisticsStateStatement":
        idx += 1
    rotations = _pallet_rotations(a, count, step)
    for f in _pallet_frames(c):
        f.delete()                                   # frames of an earlier orient/rotations call
    if rotations is None:
        pat = p.createStatement(vx.vcStatementType.TRANSPORT_PATTERN_IN, idx)
        prop(pat, "ProductVariableName").Value = parts
        prop(pat, "PatternCount").Value = vc.vcVector.new(*[float(v) for v in count])
        prop(pat, "PatternStep").Value = vc.vcVector.new(*step)
        off = vc.vcMatrix.new()
        off.translateAbs(-(count[0] - 1) * step[0] / 2.0, -(count[1] - 1) * step[1] / 2.0, base_z)
        prop(pat, "Offset").Value = off
        att = p.createStatement(vx.vcStatementType.ATTACH_PRODUCT, idx + 1)
        applied, failed = _set_props(att, {"Parent": pallet, "Child": parts}, c)
    else:
        # TransportPatternIn places every part the same way round: one TransportIn per position into its own frame
        # (turned per position), each followed by AttachProduct
        failed = _pallet_positions(p, c, tin, idx, count, step, base_z, rotations, pallet, parts, prop, vx)
    res = {"component": c.Name, "process": p.Name, "pattern": count, "step_mm": step, "parts_per_pallet": count[0] * count[1] * count[2],
           "variant": "pattern" if rotations is None else "transport_in_per_position",
           "footprint_mm": [_r(count[0] * step[0] - gap), _r(count[1] * step[1] - gap)], "removed": removed,
           "statements": [_pstatement(s) for s in p.Statements],
           "note": "Flow steps: the pallet's flow group runs through this process; the parts' flow group ends here. Link the "
                   "parts with vc_transport_link from their pick station to this component with the robot's controller. The "
                   "pallet's TransportIn takes it 'From Container' when the process is plugged into the pallet conveyor."}
    if failed:
        res["failed_properties"] = failed
    warnings = []
    if rotations is not None:
        res["rotations_deg"] = rotations
        res["note"] += (" Positions with their own orientation: one TransportIn per position into a frame 'PalPos_<n>' of "
                        "this component (TransportPatternIn cannot turn single parts).")
        if abs(size[0] - size[1]) > 1 and any(abs(r_) % 180 == 90 for r_ in rotations):
            warnings.append("Parts turned by 90 deg need %g x %g mm instead of %g x %g: with a non-square part the grid "
                            "positions overlap; use a square part or rotations of 0/180 only." % (size[1], size[0], size[0], size[1]))
    pal = a.get("pallet_size_mm")
    if pal and (res["footprint_mm"][0] > float(pal[0]) + 1 or res["footprint_mm"][1] > float(pal[1]) + 1):
        warnings.append("The pattern (%g x %g mm) is larger than the pallet (%g x %g mm): fewer parts per row or turn it." % (
            res["footprint_mm"][0], res["footprint_mm"][1], float(pal[0]), float(pal[1])))
    # stacking upwards: the pallet belongs near the floor (low roller conveyor), so that the full stack ends about at the
    # height of the infeed instead of far above it
    station_h = _prop_value(c, "ConveyorHeight")
    if isinstance(station_h, (int, float)):
        surface = float(station_h) + base_z
        top = surface + count[2] * size[2]
        res["pallet_surface_z_mm"] = _r(surface)
        res["stack_top_z_mm"] = _r(top)
        infeed = a.get("infeed_height_mm")
        if infeed is not None and surface > float(infeed) - 150:
            warnings.append(("The pallet surface (z=%g) is about as high as the infeed (%g mm): the stack grows %g mm above it. "
                             "Put the pallet line low (ConveyorHeight 300-400 on feeder, conveyor and this station, ShowRollers=true, "
                             "ShowBelts=false), so the full stack ends near the infeed height.") % (surface, float(infeed), top - float(infeed)))
        elif infeed is None and float(station_h) > 500:
            warnings.append("The pallet station is %g mm high. For stacking upwards a low roller conveyor (ConveyorHeight 300-400, "
                            "ShowRollers=true, ShowBelts=false) is usual, so the full stack ends near the infeed height." % float(station_h))
    if warnings:
        res["warnings"] = warnings
    return res


def _pallet_rotations(a, count, step):
    """Rotation (deg about z) per position of one layer (x fastest, then y), repeated for every layer, or None for a
    plain pattern. orient='label_outward': the part's label side (label_side, default +x) faces out of the stack."""
    rot = a.get("rotations")
    orient = (a.get("orient") or "").lower()
    n = count[0] * count[1]
    if rot is not None:
        rot = [float(v) for v in rot]
        if len(rot) not in (n, n * count[2]):
            raise ValueError("rotations: %d values (one per position of a layer) or %d (every position), not %d." % (
                n, n * count[2], len(rot)))
        return rot if len(rot) == n * count[2] else rot * count[2]
    if not orient or orient == "same":
        return None
    if orient != "label_outward":
        raise ValueError("orient: same (default) or label_outward.")
    side = (a.get("label_side") or "+x").lower()
    base = {"+x": 0.0, "+y": 90.0, "-x": 180.0, "-y": -90.0}.get(side)
    if base is None:
        raise ValueError("label_side: +x, +y, -x or -y (the side of the part that carries the label).")
    layer = []
    for j in range(count[1]):
        for i in range(count[0]):
            out = _outward_angle(i, j, count)
            layer.append(_r(_wrap180(out - base)) if out is not None else 0.0)
    return layer * count[2]


def _outward_angle(i, j, count):
    """Direction (deg) out of the layer for grid position (i, j): along the axis where the position is nearest to the
    edge; None for an inner position."""
    px = i - (count[0] - 1) / 2.0
    py = j - (count[1] - 1) / 2.0
    hx, hy = (count[0] - 1) / 2.0, (count[1] - 1) / 2.0
    fx = abs(px) / hx if hx > 0 else 0.0
    fy = abs(py) / hy if hy > 0 else 0.0
    if fx < 1 - 1e-9 and fy < 1 - 1e-9:
        return None                                # inner position: no outside
    if fx >= fy and hx > 0:
        return 0.0 if px > 0 else 180.0
    return 90.0 if py > 0 else -90.0


def _dyn_children(node):
    """Products (dynamic components) attached anywhere below node, not looking into the products themselves."""
    out = []
    for ch in node.Children:
        if isinstance(ch, vc.vcComponent):
            if getattr(ch, "IsDynamic", False):
                out.append(ch)
            continue
        out.extend(_dyn_children(ch))
    return out


def _all_products(node, out):
    for ch in node.Children:
        if isinstance(ch, vc.vcComponent) and getattr(ch, "IsDynamic", False):
            out.append(ch)
        _all_products(ch, out)
    return out


def _product_kind(c):
    import re
    return re.sub(r"[\s#_]*\d+$", "", c.Name).strip()


def _match_positions(rels, expected, tol_mm, tol_deg):
    """Matches placed parts (name, x, y, z, rx, ry, rz relative to the pallet) with the expected positions (same form):
    nearest position per part. Returns (rows, worst offset, worst angle, outside, duplicates)."""
    rows, used, outside, dup = [], {}, [], []
    worst_d = worst_a = 0.0
    for name, x, y, z, rx, ry, rz in rels:
        best = None
        for en, ex, ey, ez, erx, ery, erz in expected:
            d = math.sqrt((x - ex) ** 2 + (y - ey) ** 2 + (z - ez) ** 2)
            if best is None or d < best[0]:
                ang = max(abs(_wrap180(rx - erx)), abs(_wrap180(ry - ery)), abs(_wrap180(rz - erz)))
                best = (d, ang, en)
        d, ang, en = best
        worst_d, worst_a = max(worst_d, d), max(worst_a, ang)
        row = {"part": name, "position": en, "offset_mm": _r(d), "angle_deg": _r(ang)}
        rows.append(row)
        if d > tol_mm or ang > tol_deg:
            outside.append(row)
        if en in used:
            dup.append(en)
        used[en] = name
    return rows, worst_d, worst_a, outside, dup


def _palletize_verify(a, c):
    """After a run: are the parts on the pallets where the palletizing process should have put them? Counts the parts
    per pallet, compares every part's pose relative to its pallet with the expected position (tolerance_mm, default 1;
    tolerance_deg, default 1) and lists parts left on the station without a pallet."""
    tol_mm = float(a.get("tolerance_mm") if a.get("tolerance_mm") is not None else 1.0)
    tol_deg = float(a.get("tolerance_deg") if a.get("tolerance_deg") is not None else 1.0)
    base_w, _ = _product_frame_world(c)
    inv_base = vc.vcMatrix.new(base_w)
    inv_base.invert()
    frames = sorted(_pallet_frames(c), key=lambda f: int(f.Name.split("_")[-1]) if f.Name.split("_")[-1].isdigit() else 0)
    expected = []
    if frames:
        variant = "transport_in_per_position"
        cw = c.WorldPositionMatrix
        for f in frames:
            m = inv_base * (cw * f.PositionMatrix)
            expected.append((f.Name, m.P.X, m.P.Y, m.P.Z, m.WPR.X, m.WPR.Y, m.WPR.Z))
    else:
        pat = _pattern_positions(c)
        if pat is None:
            raise ValueError("%s has neither a TransportPatternIn nor PalPos_<n> frames: run vc_palletize first." % c.Name)
        variant = "pattern"
        for idx, (x, y, z) in pat["positions"]:
            m = vc.vcMatrix.new(base_w)
            m.translateAbs(x - base_w.P.X, y - base_w.P.Y, z - base_w.P.Z)
            m = inv_base * m
            expected.append(("%d,%d,%d" % tuple(idx), m.P.X, m.P.Y, m.P.Z, m.WPR.X, m.WPR.Y, m.WPR.Z))
    products = _all_products(_world(), [])
    pallets = [p for p in products if _dyn_children(p)]
    kinds = set()
    rows = []
    for pal in pallets:
        inv_p = pal.WorldPositionMatrix
        inv_p.invert()
        rels = []
        for part in _dyn_children(pal):
            kinds.add(_product_kind(part))
            m = inv_p * part.WorldPositionMatrix
            rels.append((part.Name, m.P.X, m.P.Y, m.P.Z, m.WPR.X, m.WPR.Y, m.WPR.Z))
        parts, wd, wa, outside, dup = _match_positions(rels, expected, tol_mm, tol_deg)
        row = {"pallet": pal.Name, "parts": len(parts), "full": len(parts) == len(expected), "max_offset_mm": _r(wd),
               "max_angle_deg": _r(wa)}
        if outside:
            row["outside_tolerance"] = outside[:20]
        if dup:
            row["same_position_twice"] = sorted(set(dup))
        rows.append(row)
    loose = [x.Name for x in _dyn_children(c) if not _dyn_children(x) and (not kinds or _product_kind(x) in kinds)]
    full = [r for r in rows if r["full"]]
    accepted = bool(full) and not loose and all(not r.get("outside_tolerance") and not r.get("same_position_twice") for r in rows)
    res = {"component": c.Name, "variant": variant, "positions": len(expected), "tolerance_mm": tol_mm,
           "tolerance_deg": tol_deg, "pallets": rows, "full_pallets": len(full), "accepted": accepted}
    if loose:
        res["loose_parts_on_station"] = loose[:20]
    problems = []
    if not full:
        problems.append("no full pallet in the layout (%d positions): run longer, or the pallet left to a sink that deletes "
                        "it (check before it leaves, e.g. without the link to the sink)" % len(expected))
    if any(r.get("outside_tolerance") for r in rows):
        problems.append("parts outside the tolerance: see pallets[].outside_tolerance")
    if any(r.get("same_position_twice") for r in rows):
        problems.append("two parts on the same position")
    if loose:
        problems.append("parts on the station that are not on a pallet (stuck in the process)")
    if problems:
        res["problems"] = problems
        if variant == "transport_in_per_position":
            res["hint"] = ("The variant with one TransportIn per position did not place the parts as expected. Report it; "
                           "until then use vc_palletize without orient/rotations (VC's pattern, all parts the same way round).")
    return res


def _pallet_frames(c):
    out = []
    for f in _all_features(c.RootFeature):
        if f.Name.startswith("PalPos_") and type(f).__name__ == "vcFrameFeature":
            out.append(f)
    return out


def _pallet_positions(p, c, tin, idx, count, step, base_z, rotations, pallet, parts, prop, vx):
    """One TransportIn + AttachProduct per position; each TransportIn places into a frame turned for that position.
    The frames sit where the pallet's product frame is (component coordinates)."""
    import vcFeatures as vf
    base_w, _ = _product_frame_world(c)
    inv = c.WorldPositionMatrix
    inv.invert()
    base = inv * base_w                              # product frame in component coordinates
    failed, k, pos = {}, 0, idx
    for lz in range(count[2]):
        for j in range(count[1]):
            for i in range(count[0]):
                m = vc.vcMatrix.new(base)
                m.translateRel(-(count[0] - 1) * step[0] / 2.0 + i * step[0], -(count[1] - 1) * step[1] / 2.0 + j * step[1],
                               base_z + lz * step[2])
                m.rotateRelZ(rotations[k])
                f = c.RootFeature.create(vf.vcFeatureType.FRAME, "PalPos_%d" % (k + 1))
                f.PositionMatrix = m
                st = p.createStatement(vx.vcStatementType.TRANSPORT_IN, pos)
                var = "%s_%d" % (parts, k + 1)
                prop(st, "ProductVariableName").Value = var
                fr = prop(st, "ProductPositionFrame")
                if fr is not None:
                    try:
                        fr.Value = f
                    except Exception:
                        try:
                            fr.Value = f.Name
                        except Exception as e:
                            failed["PalPos_%d" % (k + 1)] = str(e)
                att = p.createStatement(vx.vcStatementType.ATTACH_PRODUCT, pos + 1)
                _, fl = _set_props(att, {"Parent": pallet, "Child": var}, c)
                failed.update(fl or {})
                pos += 2
                k += 1
    c.rebuild()
    return failed


# ---------------------------------------------------------------- Camera framing

def visible_bounds(a):
    """World box around the given components (their whole trees). Floor markings are left out when other
    components exist, so that a large floor plate does not shrink the cell in the picture."""
    boxes = []
    for n in a.get("components") or []:
        try:
            c = _comp(n)
            b = _box_world(c.WorldPositionMatrix, c.BoundingBox)
        except Exception:
            continue
        if b is not None:
            boxes.append(b)
    if not boxes:
        return {"empty": True}
    solid = [b for b in boxes if b[1][2] - b[0][2] >= 30] or boxes
    lo = [min(b[0][k] for b in solid) for k in range(3)]
    hi = [max(b[1][k] for b in solid) for k in range(3)]
    return {"min": lo, "max": hi}


# ---------------------------------------------------------------- Script scheduler repair

def repair_scheduler(a=None):
    """Removes orphaned entries from VC's Python script scheduler. Changing a script while the simulation is paused
    leaves the old script module in vcScheduler.exec_queue (its __name__ is None); at the next run scheduling it raises
    'Invalid use of schedule' and stops all scripts. In the reset state the queue must be empty, so everything left
    there is removed; during a run only orphaned modules are removed."""
    try:
        from vcInfra import vcScheduler as S
    except Exception as e:
        return {"repaired": 0, "error": str(e)}
    inst = S.instance
    at_reset = vc.getSimulation().SimTime <= 0
    removed = []
    for queue in (inst.exec_queue, inst.init_queue):
        for k in list(queue.keys()):
            orphan = getattr(k, "__name__", None) is None
            if orphan or (at_reset and queue is inst.exec_queue):
                try:
                    inst.remove_script(k)
                except Exception:
                    queue.pop(k, None)
                removed.append("orphan" if orphan else str(getattr(k, "__name__", "?")))
    return {"repaired": len(removed), "removed": removed, "at_reset": at_reset}


# ---------------------------------------------------------------- Plausibility check of a layout

LAYOUT_PRINCIPLES = [
    "Nothing sits inside something else (no interpenetration), except parts plugged together on purpose.",
    "Everything stands upright (rx = ry = 0) on the floor or on something that carries it; nothing floats or sinks into the floor.",
    "What carries something is larger than the foot of what it carries (pedestal, table, conveyor: at least 20 % larger).",
    "Sizes fit each other and the task: tool to part, part to conveyor width, robot reach to the work area.",
    "Parameters of generic models stay in a sensible range; change positions rather than distorting proportions.",
    "Keep clearance between components that are not connected (paths, moving parts, people).",
    "Robots and workers stand on the loading side of the stations they serve (in front of a machine door, not behind it).",
]


def _box_world(m, b):
    """World axis-aligned box ([min x,y,z], [max x,y,z]) of a local bounding box b under matrix m, or None if empty."""
    h, ctr = b.HalfDiagonal, b.Center
    if abs(h.X) + abs(h.Y) + abs(h.Z) < 1e-6:
        return None
    lo, hi = [1e18] * 3, [-1e18] * 3
    for sx in (-1, 1):
        for sy in (-1, 1):
            for sz in (-1, 1):
                p = m * vc.vcVector.new(ctr.X + sx * h.X, ctr.Y + sy * h.Y, ctr.Z + sz * h.Z)
                for k, v in enumerate((p.X, p.Y, p.Z)):
                    lo[k] = min(lo[k], v)
                    hi[k] = max(hi[k], v)
    return lo, hi


def _carrier_chain(c):
    """Names of the components c is attached to, nearest first (pedestal, robot, conveyor...)."""
    out = []
    p = c.Parent
    guard = 0
    while p is not None and guard < 30:
        guard += 1
        owner = getattr(p, "Component", None)
        if owner is None:
            break
        if owner.Name != c.Name and owner.Name not in out:
            out.append(owner.Name)
        p = owner.Parent if owner.Name != c.Name else p.Parent
    return out


def _is_robot(c):
    return any("ROBOT_CONTROLLER" in str(b.Type) for b in c.getBehaviors())


def _connected_names(c):
    out = set()
    for i in _interfaces(c):
        try:
            if isinstance(i, vb.vcOneToManyInterface):
                out.update(x.Name for x in i.ConnectedComponents)
            elif i.ConnectedComponent is not None:
                out.add(i.ConnectedComponent.Name)
        except Exception:
            pass
    return out


def _size_props(c):
    names = []
    for p in c.Properties:
        n = p.Name
        if any(k in n for k in ("Diameter", "Width", "Length", "Size")) and isinstance(p.Value, (int, float)) and "::" not in n:
            names.append(n)
    return names[:6]


def layout_check(a):
    """Checks a layout against general plausibility principles (any domain): interpenetration, too little clearance,
    tilted or upside-down components, floating or sunken components, carriers smaller than what they carry,
    generic models scaled out of proportion, tools too small for the part, parts wider than the conveyor, robot
    transfers driven linearly across the robot."""
    w = _world()
    # the resource location markers of process components (ShowResourceLocation) are geometry too and would be
    # reported as "interpenetration" with whatever stands at the resource position: hidden during the check
    markers = []
    for c in w.Components:
        mp = _find_prop(c, "ShowResourceLocation")
        if mp is not None and mp.Value is True:
            markers.append((c, mp))
    modified = w.LayoutModified
    try:
        for c, mp in markers:
            mp.Value = False
        if markers:
            _sim_update()
        return _layout_check(a, w)
    finally:
        for c, mp in markers:
            try:
                mp.Value = True
            except Exception:
                pass
        try:
            w.LayoutModified = modified
        except Exception:
            pass


_REACH_CACHE = {}
_REACH_HEIGHTS = (-300.0, 0.0, 300.0, 600.0, 900.0, 1200.0, 1500.0, 1800.0, 2100.0)


def _reach_estimate(c, use_property=True):
    """(reach in mm, how it was found, reach_source) of a robot: its Reach property ('property'), else ('ik_estimate')
    the farthest point in J1's zero direction that the inverse kinematics reaches with the flange pointing straight
    down (the only orientation a 4-axis palletizer has), the coupled joint limits respected, sampled radially at nine
    heights from 300 below to 2100 above the base; cached per model. (None, None, None) if unknown."""
    if use_property:
        p = _find_prop(c, "Reach")
        try:
            if p is not None and float(p.Value) > 0:
                return float(p.Value), "Reach property", "property"
        except Exception:
            pass
    try:
        import vcRobotics as vr
        _, ctrl, _ = _robot(c.Name)
        joints = list(ctrl.Joints)
        key = (getattr(c, "VCID", None) or c.Name, tuple((str(j.Name), str(j.MinValue), str(j.MaxValue)) for j in joints))
        if key in _REACH_CACHE:
            return _REACH_CACHE[key]
        seed = [j.CurrentValue for j in joints]
        root = c.WorldPositionMatrix
        inv = c.WorldPositionMatrix
        inv.invert()
        conv = _j1_measure(c, ctrl)
        ang = math.radians(root.WPR.Z + conv["zero_deg"])

        def ok(r, dz):
            m = _down_matrix(root.P.X + r * math.cos(ang), root.P.Y + r * math.sin(ang), root.P.Z + dz)
            mt = ctrl.createTarget()
            mt.TargetMode = vr.vcMotionTargetMode.ROBOTROOT
            mt.JointValues = seed
            mt.Target = inv * m
            for cfg, w in enumerate(mt.getConfigWarnings()):
                if int(w) != 0:
                    continue
                q = _ik(ctrl, inv, m, seed, cfg, "", vr)
                if q is not None and not _limit_violations(joints, q):
                    return True
            return False
        best, best_dz = 0.0, None
        for dz in _REACH_HEIGHTS:
            lo, hi = 100.0, 6000.0
            if not ok(lo, dz):
                # close to the base it may be blocked by the robot itself: start the search farther out
                lo = next((r for r in (400.0, 800.0, 1200.0) if ok(r, dz)), None)
                if lo is None:
                    continue
            for _ in range(14):
                mid = (lo + hi) / 2.0
                if ok(mid, dz):
                    lo = mid
                else:
                    hi = mid
            if lo > best:
                best, best_dz = lo, dz
        if best <= 0:
            out = (None, None, None)
        else:
            out = (best, "ik_estimate: inverse kinematics with the flange pointing down, farthest at %g mm above the base, "
                         "J1 %s" % (best_dz, conv["source"].split(" (")[0]), "ik_estimate")
        _REACH_CACHE[key] = out
        return out
    except Exception:
        return None, None, None


def _is_fence(c):
    return _find_prop(c, "FenceLength") is not None or _find_prop(c, "FenceHeight") is not None or "fence" in c.Name.lower()


def _layout_check(a, w):
    clearance = float(a.get("clearance_mm") if a.get("clearance_mm") is not None else 50)
    part = a.get("part_size_mm")
    only = set(a.get("components") or [])
    comps = []
    for c in w.Components:
        if getattr(c, "IsDynamic", False):
            continue
        vis = _find_prop(c, "Visible")
        if vis is not None and vis.Value is False:
            continue
        comps.append(c)
    info = {}
    for c in comps:
        m = c.WorldPositionMatrix
        try:
            own = _box_world(m, c.Geometry.BoundingBox)
        except Exception:
            own = None
        try:
            tree = _box_world(m, c.BoundingBox)
        except Exception:
            tree = own
        info[c.Name] = {"c": c, "own": own, "tree": tree or own, "chain": _carrier_chain(c),
                        "conn": _connected_names(c), "robot": _is_robot(c), "fence": _is_fence(c),
                        # humans and mobile robots move: no clearance warnings for them
                        "mobile": any("resource" in i.Name.lower() for i in _interfaces(c))}
    issues = []

    def add(sev, rule, names, msg, fix=None):
        if only and not any(n in only for n in names):
            return
        e = {"severity": sev, "rule": rule, "components": names, "message": msg}
        if fix:
            e["fix"] = fix
        issues.append(e)

    def is_tool(name):
        ch = info[name]["chain"]
        return bool(ch) and ch[0] in info and info[ch[0]]["robot"]

    # Calibrated on the 144 example layouts of Visual Components: floor markings, modular parts that join (fences,
    # walls, conveyors, pallets), parts that only touch (box on pallet), signs and charts are not reported.
    import re
    for n, d in info.items():
        t = d["tree"]
        d["base"] = re.sub(r"(\s*#\s*\d+|\s*\d+)$", "", n).strip().lower()
        if t is None:
            d["flat"] = d["thin"] = False
            continue
        dims = [t[1][k] - t[0][k] for k in range(3)]
        d["flat"] = dims[2] < 30 and t[0][2] < 30           # floor marking, pathway, floor line
        d["thin"] = min(dims) < 30 and not d["flat"]         # sign, logo, chart, plate

    # 1. orientation
    for n, d in info.items():
        if is_tool(n) or d["flat"] or d["thin"]:
            continue
        m = d["c"].WorldPositionMatrix
        wpr = m.WPR
        rx, ry = abs(wpr.X), abs(wpr.Y)
        if rx > 170 or ry > 170:
            if d["robot"] and (d["chain"] or m.P.Z > 1500):
                add("info", "upright", [n], "%s hangs upside down at z=%g (ceiling mount)." % (n, _r(m.P.Z)),
                    "fine if intended; a floor robot needs rx=0 ry=0")
            else:
                add("error" if d["robot"] else "warning", "upright", [n],
                    "%s is upside down near the floor (rx=%g, ry=%g, z=%g)." % (n, _r(wpr.X), _r(wpr.Y), _r(m.P.Z)),
                    "vc_set_transform component=%s rx=0 ry=0 (only a deliberate ceiling mount may hang)" % n)
        elif rx > 1 or ry > 1:
            sev = "warning" if d["robot"] and not d["chain"] else "info"
            add(sev, "upright", [n], "%s is tilted (rx=%g, ry=%g)." % (n, _r(wpr.X), _r(wpr.Y)),
                "vc_set_transform component=%s rx=0 ry=0 unless the tilt is intended" % n)

    # 2. floor: floating / sunken (free-standing components that are not plugged to anything)
    for n, d in info.items():
        if d["chain"] or d["tree"] is None or d["flat"] or d["thin"] or d["conn"]:
            continue
        lo, hi = d["tree"]
        if lo[2] < -20:
            add("warning", "floor", [n], "%s reaches %g mm below the floor." % (n, _r(-lo[2])),
                "raise it to z=%g unless it stands in a pit" % _r(d["c"].WorldPositionMatrix.P.Z - lo[2]))
        elif lo[2] > 20:
            below = []
            for m2, d2 in info.items():
                if m2 == n or d2["tree"] is None:
                    continue
                l2, h2 = d2["tree"]
                # something below it reaches up to its bottom (a table with a monitor on it is taller than its top)
                if l2[0] < hi[0] and h2[0] > lo[0] and l2[1] < hi[1] and h2[1] > lo[1] and l2[2] < lo[2] + 30 and h2[2] >= lo[2] - 60:
                    below.append(m2)
            if not below:
                add("warning", "floor", [n], "%s floats %g mm above the floor with nothing below it." % (n, _r(lo[2])),
                    "put it on the floor (z=%g) or on a stand; ignore for deliberate wall or ceiling mounts" % _r(d["c"].WorldPositionMatrix.P.Z - lo[2]))

    # 3. a standing articulated robot's stand is at least as large as the robot's base (VC's own layouts: median 1.25 x the narrow side)
    for n, d in info.items():
        if not d["robot"] or d["own"] is None or not d["chain"] or d["chain"][0] not in info:
            continue
        wpr = d["c"].WorldPositionMatrix.WPR
        if abs(wpr.X) > 5 or abs(wpr.Y) > 5:
            continue                                        # hanging or wall mount (delta, gantry, ceiling)
        try:
            _, rc, _ = _robot(n)
            if rc is None or len(list(rc.Joints)) < 5:
                continue                                    # SCARA, delta, gantry: no pedestal rule
        except Exception:
            continue
        carrier = d["chain"][0]
        cd = info[carrier]
        if cd["robot"] or cd["own"] is None or any("SERVO" in str(b.Type) for b in cd["c"].getBehaviors()):
            continue                                        # track, positioner or another robot
        lo, hi = d["own"]
        l2, h2 = cd["own"]
        foot = sorted([hi[0] - lo[0], hi[1] - lo[1]])
        top = sorted([h2[0] - l2[0], h2[1] - l2[1]])
        if foot[0] < 50 or top[0] < 0.5 * foot[0]:
            continue                                        # abstract mount (controller without a real stand)
        looks = _find_prop(cd["c"], "Looks")
        round_ = (looks is not None and str(looks.Value).lower() == "round") or _find_prop(cd["c"], "PedestalDiameter") is not None and looks is None
        need = math.hypot(foot[0], foot[1]) if round_ else foot[0]
        if top[0] < need:
            props = _size_props(cd["c"])
            want = int(math.ceil((1.0 if round_ else 1.25) * need / 50.0) * 50)
            add("warning", "carrier_size", [carrier, n],
                "%s (%g x %g mm%s) is too small for the base of %s (%g x %g mm)%s."
                % (carrier, _r(top[1]), _r(top[0]), ", round" if round_ else "", n, _r(foot[1]), _r(foot[0]),
                   ": the corners of the base stick out" if round_ else ""),
                "enlarge %s to about %d mm%s" % (carrier, want, (" via " + ", ".join(props)) if props else " or choose a larger stand"))

    # 3b. a robot serving a station stands on its loading side (in front of the machine door, not behind it)
    try:
        served = {}
        for l in w.ProcessController.TransportSystem.Links:
            impl = getattr(getattr(l, "Implementer", None), "Component", None)
            if impl is None:
                continue
            robots = [n for n, d in info.items() if d["robot"] and (n == impl.Name or impl.Name in d["chain"])]
            for rn in robots:
                for st in (l.Source.Component, l.Destination.Component):
                    served.setdefault(rn, set()).add(st.Name)
        for rn, stations in served.items():
            rp = info[rn]["c"].WorldPositionMatrix.P
            for sn in sorted(stations):
                if sn not in info:
                    continue
                # only machines with a housing have a door side; a conveyor end or a small station can be served from any side
                ob = info[sn]["own"] or info[sn]["tree"]
                if ob is None or min(ob[1][0] - ob[0][0], ob[1][1] - ob[0][1]) < 600 or ob[1][2] - ob[0][2] < 900:
                    continue
                front = _station_front(info[sn]["c"])
                if front is None:
                    continue
                ppos, (ux, uy), fname = front
                vx_, vy_ = rp.X - ppos.X, rp.Y - ppos.Y
                ln = (vx_ * vx_ + vy_ * vy_) ** 0.5
                if ln > 1 and (vx_ * ux + vy_ * uy) / ln < 0.3:
                    side = "behind" if (vx_ * ux + vy_ * uy) / ln < -0.3 else "beside"
                    add("warning", "loading_side", [rn, sn],
                        "%s stands %s %s; its loading side (frame %s) points towards (%g, %g)." % (rn, side, sn, fname, _r(ux), _r(uy)),
                        "vc_pm_resources action=robot_stand station=%s (places the robot in front of it), or move it to the %s side"
                        % (sn, "+X" if ux > 0.7 else "-X" if ux < -0.7 else "+Y" if uy > 0.7 else "-Y" if uy < -0.7 else "loading"))
    except Exception:
        pass

    # 3c. robot transfers driven linearly between stations on different sides (palletizers with coupled joints fold
    # through themselves there; VC reports nothing unless its joint limit tests are on)
    try:
        for l in w.ProcessController.TransportSystem.Links:
            warn = _pnp_transfer_warning(l)
            if warn:
                impl = l.Implementer.Component
                robot = next((n for n, d in info.items() if d["robot"] and impl.Name in d["chain"]), impl.Name)
                coupled = False
                try:
                    coupled = any(not _is_number(j.MinValue) or not _is_number(j.MaxValue) for j in _robot(robot)[1].Joints)
                except Exception:
                    pass
                add("warning", "transfer_motion", [robot, l.Source.Component.Name, l.Destination.Component.Name],
                    warn + (" This robot has coupled joint limits (palletizer): such a move is physically impossible." if coupled else ""),
                    "vc_pm_resources action=robot_stand controller=%s robot=%s ... approach_motion=PTP (or vc_transport_link "
                    "approach_motion=PTP), then vc_check_reach" % (impl.Name, robot))
    except Exception:
        pass

    # 3d. fences: inside a robot's reach (needs a safe zone, e.g. SafeMove) and conveyors running through a fence
    fences = [(n, d) for n, d in info.items() if d["fence"] and d["tree"] is not None]
    if fences:
        for n, d in info.items():
            if not d["robot"] or d["tree"] is None or is_tool(n):
                continue
            reach, how, source = _reach_estimate(d["c"])
            if not reach:
                continue
            p = d["c"].WorldPositionMatrix.P
            near = []
            for fn, fd in fences:
                (l, h_) = fd["tree"]
                dx = max(l[0] - p.X, 0.0, p.X - h_[0])
                dy = max(l[1] - p.Y, 0.0, p.Y - h_[1])
                near.append((math.hypot(dx, dy), fn))
            dist, fn = min(near)
            if dist < reach:
                add("info", "fence_reach", [n, fn],
                    "The fence %s is %g mm from the base of %s, inside its reach (%g mm, %s): the robot can reach over or "
                    "into it. Usual with a safe zone in the robot controller (e.g. ABB SafeMove); otherwise the fence must "
                    "stand farther away." % (fn, _r(dist), n, _r(reach), how),
                    "configure a safe zone that keeps the robot %g mm inside, or move the fence to at least %g mm "
                    "(reach plus the safety distance)" % (_r(reach - dist), _r(reach)))
                if issues and issues[-1]["rule"] == "fence_reach":
                    issues[-1]["reach_mm"] = _r(reach)
                    issues[-1]["reach_source"] = source
        for n, d in info.items():
            if d["tree"] is None or d["fence"] or not _is_conveyor(d["c"]):
                continue
            l, h_ = d["tree"]
            for fn, fd in fences:
                fl, fh = fd["tree"]
                ox = min(h_[0], fh[0]) - max(l[0], fl[0])
                oy = min(h_[1], fh[1]) - max(l[1], fl[1])
                oz = min(h_[2], fh[2]) - max(l[2], fl[2])
                if ox > 10 and oy > 10 and oz > 10:
                    add("warning", "fence_crossing", [n, fn],
                        "%s runs through the fence %s without an opening." % (n, fn),
                        "leave a gap in the fence where the conveyor passes (two segments, or a fence opening / light "
                        "curtain component) and keep the gap small enough for the safety distance")

    # 4. generic models scaled out of proportion
    for n, d in info.items():
        if d["robot"]:
            msg = _reach_warning(d["c"])
            if msg:
                add("warning", "proportions", [n], msg, "vc_set_property component=%s property=Reach value=1600 and move it farther away" % n)

    # 5. interpenetration and clearance (real geometry, VC collision test)
    def related(x, y):
        dx, dy = info[x], info[y]
        if (x in dy["chain"] or y in dx["chain"] or x in dy["conn"] or y in dx["conn"]
                or (dx["chain"] and dy["chain"] and dx["chain"][0] == dy["chain"][0] and (is_tool(x) or is_tool(y)))):
            return True
        if dx["flat"] or dy["flat"] or dx["thin"] or dy["thin"] or dx["base"] == dy["base"]:
            return True
        if dx["mobile"] or dy["mobile"]:
            return True                                    # humans and AGVs walk to and work at the stations
        if dx["fence"] and dy["fence"] and dx["tree"] is not None and dy["tree"] is not None:
            # fence segments meet at corners and share pillars there; only an overlap along a side is a mistake
            a_, b_ = dx["tree"], dy["tree"]
            ox = min(a_[1][0], b_[1][0]) - max(a_[0][0], b_[0][0])
            oy = min(a_[1][1], b_[1][1]) - max(a_[0][1], b_[0][1])
            if max(ox, oy) < 300:
                return True
        # a small part completely inside a much larger one is placed in or on it on purpose (cup in a cupboard,
        # bin in a shelf, robot inside its fence); two parts of similar size inside each other remain an error
        a, b = dx["tree"], dy["tree"]
        if a is not None and b is not None:
            def vol(t):
                return max(1.0, (t[1][0] - t[0][0]) * (t[1][1] - t[0][1]) * (t[1][2] - t[0][2]))

            def inside(s, l):
                return all(s[0][k] >= l[0][k] - 20 and s[1][k] <= l[1][k] + 20 for k in range(3))
            small, large = (a, b) if vol(a) < vol(b) else (b, a)
            if inside(small, large) and vol(small) < 0.3 * vol(large):
                return True
        return False

    def depth(x, y):
        """Smallest extent of the overlap of the two boxes: a few mm = they only touch or rest on each other."""
        a, b = info[x]["tree"], info[y]["tree"]
        if a is None or b is None:
            return 0
        return min(min(a[1][k], b[1][k]) - max(a[0][k], b[0][k]) for k in range(3))
    names = list(info)
    if len(names) > 1:
        det = w.createLayoutItem(vc.vcLayoutItemType.COLLISION_DETECTOR)
        try:
            def entry(c):
                e = vc.vcNodeListEntry.new()
                e.Node = c
                e.Scope = vc.vcNodeListEntryScope.COMPONENT
                e.Type = vc.vcNodeListEntryType.INCLUDE
                return e
            det.NodeListA = [entry(info[n]["c"]) for n in names]
            det.NodeListB = [entry(info[n]["c"]) for n in names]

            def pairs(tol):
                recs = det.testCollisions(vc.vcCollisionTestMethod.ALL_COMPONENT_COLLISIONS, tolerance=tol) if tol > 0 \
                    else det.testCollisions(vc.vcCollisionTestMethod.ALL_COMPONENT_COLLISIONS)
                out = set()
                for r in recs:
                    try:
                        x, y = r.NodeA.Component.Name, r.NodeB.Component.Name
                    except Exception:
                        continue
                    if x == y or x not in info or y not in info or related(x, y):
                        continue
                    out.add(tuple(sorted((x, y))))
                return out
            touching = pairs(0)
            hits = set(p for p in touching if depth(p[0], p[1]) >= 30)
            for x, y in sorted(hits):
                add("error", "interpenetration", [x, y], "%s and %s overlap (geometry inside each other)." % (x, y),
                    "move one of them apart (vc_measure gives the distance), or plug them together with vc_connect if they belong together")
            if clearance > 0:
                for x, y in sorted(p for p in pairs(clearance) - touching if not (info[p[0]]["mobile"] or info[p[1]]["mobile"])):
                    add("warning", "clearance", [x, y], "%s and %s are closer than %g mm." % (x, y, clearance),
                        "leave a gap (paths, moving parts, maintenance) unless they touch on purpose")
        finally:
            det.delete()

    # 6. part size against tool and conveyor
    if part:
        ps = sorted(float(v) for v in part[:2])
        for n, d in info.items():
            if is_tool(n) and d["own"] is not None:
                lo, hi = d["own"]
                ts = sorted([hi[0] - lo[0], hi[1] - lo[1]])
                if ts[0] < 0.4 * ps[0] or ts[1] < 0.4 * ps[1]:
                    add("warning", "tool_size", [n], "Tool %s (%g x %g mm) is small for the part (%g x %g mm)." % (n, _r(ts[1]), _r(ts[0]), ps[1], ps[0]),
                        "use a tool covering at least about half of the part, e.g. Parametric Suction Cup Gripper with more cups")
            cw = _find_prop(d["c"], "ConveyorWidth")
            if cw is not None and isinstance(cw.Value, (int, float)) and cw.Value < ps[0]:
                add("warning", "conveyor_width", [n], "Conveyor %s (width %g mm) is narrower than the part (%g mm)." % (n, cw.Value, ps[0]),
                    "vc_set_property component=%s property=ConveyorWidth value=%d" % (n, int(math.ceil(ps[0] * 1.15 / 50.0) * 50)))
    order = {"error": 0, "warning": 1, "info": 2}
    issues.sort(key=lambda e: order.get(e["severity"], 3))
    return {"checked": len(info), "errors": sum(1 for e in issues if e["severity"] == "error"),
            "warnings": sum(1 for e in issues if e["severity"] == "warning"), "issues": issues,
            "ok": not issues, "principles": LAYOUT_PRINCIPLES}


def component_size(a):
    """Size of components (bounding box in their own axes) and their top height in the world."""
    out = []
    for n in a.get("components") or []:
        comp = _comp(n)
        b = comp.BoundingBox
        h, ctr = b.HalfDiagonal, b.Center
        p = comp.WorldPositionMatrix.P
        out.append({"component": comp.Name, "size_mm": [_r(2 * h.X), _r(2 * h.Y), _r(2 * h.Z)],
                    "top_z_mm": _r(p.Z + ctr.Z + h.Z)})
    return {"components": out}

# ---------------------------------------------------------------- Animated glTF export (vc_export_animation)
# The recorder samples IN the simulation once per frame. VC brings joint values and world matrices up to date only when
# it renders (at speed 20 only every few hundred ms: a srv.move then jumps to its end, components moved by scripts lag
# behind by up to metres). vcSimulation.update() before reading makes them current at every sample (checked in VC 5.1:
# door 0 -> 550 mm by srv.move, plate moved by PositionMatrix with a child link), so the world matrices are recorded
# directly and no replay is needed. The plugin (GltfExport.cs) builds the GLB from the files written here.

_GLTF_RECORDER_NAME = "GLTF_Recorder"

_GLTF_RECORDER = '''import vcCore as vc, builtins
comp = vc.getComponent()
async def OnRun():
    # parameters are read here, not at module level: a script with unchanged text is not recompiled
    st = getattr(builtins, "_vcmcp_gltf", None)
    if not st:
        return
    sim = vc.getSimulation()
    step = 1.0 / st["fps"]
    frame = 0
    while frame < st["frames"]:
        sim.update()
        st["sample"](frame, sim.SimTime)
        frame += 1
        wait = frame * step - sim.SimTime
        await vc.delay(wait if wait > 0.0001 else 0.0001)
'''


def _gltf_color(col):
    try:
        return [float(col.R), float(col.G), float(col.B), float(col.A)]
    except Exception:
        return [0.7, 0.7, 0.7, 1.0]


def _gltf_material(st, s, node, comp):
    """Material of a triangle set as VC shows it: a node (or a node above it) with MaterialInheritance FORCE_INHERIT and a
    NodeMaterial overrides the set (e.g. LED colour); otherwise the set's own material, then the node materials up to the
    component and the component's Material property; without any material VC draws its default orange."""
    m = None
    n = node
    while n is not None:
        try:
            if str(getattr(n, "MaterialInheritance", "")).endswith("FORCE_INHERIT") and getattr(n, "NodeMaterial", None) is not None:
                m = n.NodeMaterial
                break
        except Exception:
            pass
        if isinstance(n, vc.vcComponent):
            break
        n = n.Parent
    if m is None:
        try:
            m = s.Material
        except Exception:
            m = None
    if m is None:
        n = node
        while n is not None and m is None:
            m = getattr(n, "NodeMaterial", None)
            if isinstance(n, vc.vcComponent):
                break
            n = n.Parent
    if m is None:
        p = _find_prop(comp, "Material")
        try:
            m = p.Value if p is not None else None
        except Exception:
            m = None
    name = m.Name if m is not None else "__default"
    mats = st["materials"]
    if name in st["mat_index"]:
        return st["mat_index"][name]
    info = {"name": name, "diffuse": [1.0, 0.345, 0.0, 1.0], "opacity": 1.0}   # VC default: Visual Components Orange
    if m is not None:
        info["diffuse"] = _gltf_color(m.Diffuse)
        try:
            info["opacity"] = float(m.Opacity)
        except Exception:
            pass
        try:
            tex = m.Texture
            if tex is not None:
                import os
                # vcBitmap.save writes BMP whatever the extension says; the plugin converts it to PNG
                path = os.path.join(st["work"], "tex_%d.bmp" % len(mats))
                tex.save(path)
                if os.path.exists(path):
                    info["texture"] = path
        except Exception as ex:
            st["warnings"].append("Texture of material %s not saved: %s" % (name, ex))
    st["mat_index"][name] = len(mats)
    mats.append(info)
    return len(mats) - 1


def _gltf_set_record(st, s, node, comp):
    """Writes points (node coordinates, mm), indices and texture coordinates of a triangle set to geo.bin once per
    signature (material, counts, point sums and extent from the real points: VC 5.1 reports the same set bounding box for
    different blocks) and returns the record; identical sets (e.g. products of one type) are written once."""
    from array import array
    pts = array("f")
    for p in s.Points:
        pts.append(p.X)
        pts.append(p.Y)
        pts.append(p.Z)
    idx = array("I", s.TriangleIndices)
    xs, ys, zs = pts[0::3], pts[1::3], pts[2::3]
    mat = _gltf_material(st, s, node, comp)
    sig = (mat, len(idx), len(xs), round(sum(xs), 1), round(sum(ys), 1), round(sum(zs), 1), round(min(xs), 2), round(max(xs), 2),
           round(min(ys), 2), round(max(ys), 2), round(min(zs), 2), round(max(zs), 2), sum(idx[:60]))
    rec = st["set_cache"].get(sig)
    if rec is not None:
        return rec
    fh = st["geo"]
    rec = {"mat": mat, "crease": float(getattr(s, "CreaseAngle", 45.0) or 0.0), "npts": len(pts) // 3, "ntri": len(idx) // 3,
           "pos": fh.tell(), "sig": sig}
    pts.tofile(fh)
    rec["idx"] = fh.tell()
    idx.tofile(fh)
    try:
        if s.UseTextureCoordinates:
            uv = array("f", s.TextureCoordinates)
            if len(uv) == 2 * rec["npts"]:
                rec["uv"] = fh.tell()
                uv.tofile(fh)
    except Exception:
        pass
    st["set_cache"][sig] = rec
    st["triangles"] += rec["ntri"]
    return rec


def _gltf_node_sets(node):
    out = []
    try:
        g = node.Geometry
        for i in range(g.GeometrySetCount):
            s = g.getGeometrySet(i)
            # only triangle sets: TEXT_3D_SET and FRAME_SET have no TriangleCount
            if getattr(s, "TriangleCount", 0) and s.PointCount:
                out.append(s)
    except Exception:
        pass
    return out


def _gltf_mesh(st, recs):
    """Mesh id for a list of set records; identical node geometry (e.g. products of one type) shares one mesh."""
    if not recs:
        return None
    key = tuple(sorted((r["pos"], r["mat"]) for r in recs))
    mid = st["mesh_index"].get(key)
    if mid is None:
        mid = len(st["meshes"])
        st["mesh_index"][key] = mid
        st["meshes"].append({"sets": recs})
    return mid


def _gltf_nodes(comp):
    """The component (its own root node) and all link nodes below it, without attached components."""
    res = [comp]
    stack = list(comp.Children)
    while stack:
        n = stack.pop(0)
        if isinstance(n, vc.vcComponent):
            continue
        res.append(n)
        try:
            stack.extend(n.Children)
        except Exception:
            pass
    return res


def _gltf_chain(node):
    chain = []
    n = node
    while n is not None and not isinstance(n, vc.vcComponent):
        chain.append(n)
        n = n.Parent
    return chain


def _gltf_unique_key(st, key):
    k, i = key, 2
    while k in st["keys"]:
        k = "%s#%d" % (key, i)
        i += 1
    st["keys"].add(k)
    return k


def _gltf_light_type(c):
    for pname in ("GLTF_LIGHT", "BLENDER_OBJECT_TYPE"):
        p = _find_prop(c, pname)
        if p is not None:
            v = str(p.Value or "").upper()
            if pname == "BLENDER_OBJECT_TYPE" and not v.endswith("LIGHT"):
                return None
            return v or "POINT_LIGHT"
    return None


def _gltf_add_component(st, c, frame):
    """Tracks every node of a component that has geometry (or a light). Dynamic components get their start frame."""
    from array import array
    if st["comp_ids"].get(id(c)) is c:
        return 0
    st["comps"].append(c)
    st["comp_ids"][id(c)] = c
    light = _gltf_light_type(c)
    if light:
        props = {}
        for p in c.Properties:
            try:
                v = p.Value
                if isinstance(v, (int, float, str, bool)):
                    props[p.Name] = v
                elif hasattr(v, "R"):
                    props[p.Name] = _gltf_color(v)
            except Exception:
                pass
        st["tracks"].append({"key": _gltf_unique_key(st, c.Name + "|"), "comp": c.Name, "node": "", "c": c, "n": c, "chain": [],
                             "light": light, "light_props": props, "mesh": None, "variants": {}, "start": frame, "end": None,
                             "m": array("f"), "v": bytearray()})
        return 1
    added = 0
    var = st["variant_meshes"].get(id(c))
    for n in _gltf_nodes(c):
        nname = "" if n is c else n.Name
        vm = (var or {}).get(nname)
        if vm is not None:
            base, variants = vm
        else:
            base = _gltf_mesh(st, [_gltf_set_record(st, s, n, c) for s in _gltf_node_sets(n)])
            variants = {}
        if base is None and not variants:
            continue
        st["tracks"].append({"key": _gltf_unique_key(st, c.Name + "|" + nname), "comp": c.Name, "node": nname, "c": c, "n": n,
                             "chain": _gltf_chain(n), "mesh": base, "variants": variants, "start": frame, "end": None,
                             "m": array("f"), "v": bytearray()})
        added += 1
    if not added and frame == 0:
        st["warnings"].append("Component %s has no geometry." % c.Name)
    return added


def _gltf_dump_variants(st, spec):
    """Geometry variants of a property that rebuilds the geometry (e.g. LED Color): sets present for every value form the
    base mesh, the others a variant mesh per value (index order changes between values, so sets are matched by signature)."""
    c = spec["c"]
    p = spec["prop"]
    original = p.Value
    per_node = {}      # node name -> {value: [sig, ...]}
    try:
        for v in spec["values"]:
            try:
                p.Value = v
            except Exception:
                p.Value = type(original)(v) if original is not None else v
            try:
                c.rebuild()
            except Exception:
                pass
            for n in _gltf_nodes(c):
                nname = "" if n is c else n.Name
                sigs = [_gltf_set_record(st, s, n, c)["sig"] for s in _gltf_node_sets(n)]
                per_node.setdefault(nname, {})[v] = sigs
    finally:
        p.Value = original
        try:
            c.rebuild()
        except Exception:
            pass
    result = {}
    vals = spec["values"]
    for nname, by_val in per_node.items():
        lists = [by_val.get(v, []) for v in vals]
        common = set(lists[0]).intersection(*[set(x) for x in lists[1:]]) if lists else set()
        base_sigs = [s for s in lists[0] if s in common] if lists else []
        base = _gltf_mesh(st, [st["set_cache"][s] for s in base_sigs])
        variants = {}
        for i, v in enumerate(vals):
            extra = [s for s in by_val.get(v, []) if s not in common]
            if extra:
                recs = [dict(st["set_cache"][s], emissive=True) for s in extra]
                variants[i] = _gltf_mesh(st, recs)
        if base is not None or variants:
            result[nname] = (base, variants)
    st["variant_meshes"][id(c)] = result
    return sum(len(v[1]) for v in result.values())


def _gltf_on_add(*args):
    import builtins
    st = getattr(builtins, "_vcmcp_gltf", None)
    if st is None:
        return
    for x in args:
        if isinstance(x, vc.vcComponent):
            st["pending"].append(x)


def _gltf_unhook(st):
    w = _world()
    if "OnAdd" in (st.get("handlers") or []):
        try:
            w.Components.OnAdd -= _gltf_on_add
        except Exception:
            pass
    if "OnDynamicComponent" in (st.get("handlers") or []):
        try:
            w.OnDynamicComponent -= _gltf_on_add
        except Exception:
            pass
    st["handlers"] = []


def _gltf_sample(frame, simtime):
    import builtins
    st = builtins._vcmcp_gltf
    if st["dynamic"]:
        # components created during the run (feeders, process modeling): the add events do not reach Python scripts
        # reliably, so the component count is compared every frame and new ones are looked up by identity
        comps = vc.getWorld().Components   # inside a script only its own world may be used
        n = len(comps)
        if n != st["ncomp"]:
            st["ncomp"] = n
            for c in comps:
                if st["comp_ids"].get(id(c)) is not c and c.Name != _GLTF_RECORDER_NAME:
                    st["pending"].append(c)
    if st["pending"]:
        pend, st["pending"] = st["pending"], []
        for c in pend:
            try:
                if c.IsValid and c.Name != _GLTF_RECORDER_NAME:
                    _gltf_add_component(st, c, frame)
                    # hierarchical products (assemblies): their child components with all nodes
                    stack = list(c.Children)
                    while stack:
                        ch = stack.pop()
                        if isinstance(ch, vc.vcComponent):
                            _gltf_add_component(st, ch, frame)
                        try:
                            stack.extend(ch.Children)
                        except Exception:
                            pass
            except Exception as ex:
                st["warnings"].append("New component not recorded: %s" % ex)
    for t in st["tracks"]:
        if t["end"] is not None:
            continue
        try:
            c = t["c"]
            if not c.IsValid:
                raise ValueError("removed")
            m = t["n"].WorldPositionMatrix
            vis = bool(c.Visible)
            if vis:
                for nn in t["chain"]:
                    if not getattr(nn, "Visible", True):
                        vis = False
                        break
        except Exception:
            t["end"] = frame
            continue
        N, O, A, P = m.N, m.O, m.A, m.P
        t["m"].extend((N.X, N.Y, N.Z, O.X, O.Y, O.Z, A.X, A.Y, A.Z, P.X, P.Y, P.Z))
        t["v"].append(1 if vis else 0)
    for spec in st["variants"]:
        try:
            val = spec["prop"].Value
            i = spec["values"].index(val) if val in spec["values"] else 255
        except Exception:
            i = 255
        spec["rec"].append(i)
    cam = st["camera"]
    if cam is not None:
        try:
            e, o = cam.Eye, cam.CenterOfInterest
            st["cam"].extend((e.X, e.Y, e.Z, o.X, o.Y, o.Z))
        except Exception:
            st["camera"] = None
    st["times"].append(simtime)
    st["frame"] = frame


def gltf_prepare(a):
    """Reset state: dumps the geometry, sets up the recorder (component GLTF_Recorder) and its parameters. The plugin then
    starts the simulation WITHOUT another reset (a reset restores the state of the last run start)."""
    import builtins
    import os
    import vcBehaviors as vb
    from array import array
    w = _world()
    work = a["work"]
    os.makedirs(work, exist_ok=True)
    gltf_cleanup({})
    fps = float(a.get("fps") or 25)
    st = {"work": work, "fps": fps, "frames": int(round(float(a["duration_s"]) * fps)) + 1, "materials": [], "mat_index": {},
          "set_cache": {}, "meshes": [], "mesh_index": {}, "tracks": [], "comps": [], "keys": set(), "warnings": [],
          "variant_meshes": {}, "variants": [], "pending": [], "times": [], "cam": array("f"), "camera": None, "triangles": 0,
          "frame": -1, "handlers": [], "comp_ids": {}, "ncomp": 0, "dynamic": False}
    st["geo"] = open(os.path.join(work, "geo.bin"), "wb")
    try:
        names = a.get("components")
        if names:
            comps = [_comp(n) for n in names]
        else:
            comps = [c for c in w.Components if c.Name != _GLTF_RECORDER_NAME and not c.Name.startswith("__MCP")]
        # property variants: explicit list and/or the LED shorthand (every selected component that has the property)
        specs = list(a.get("variants") or [])
        if a.get("led_property"):
            for c in comps:
                if _find_prop(c, a["led_property"]) is not None:
                    specs.append({"component": c.Name, "property": a["led_property"], "values": a.get("led_values")})
        for sp in specs:
            c = _comp(sp["component"])
            p = _find_prop(c, sp["property"])
            if p is None:
                raise ValueError("Component %s has no property %s." % (c.Name, sp["property"]))
            vals = sp.get("values")
            if not vals:
                vals = list(getattr(p, "AllowedValues", None) or getattr(p, "StepValues", None) or [])
            if not vals:
                raise ValueError("Property %s of %s has no step values; give the values." % (sp["property"], c.Name))
            spec = {"c": c, "prop": p, "component": c.Name, "property": sp["property"], "values": list(vals), "rec": bytearray()}
            n = _gltf_dump_variants(st, spec)
            if n == 0:
                st["warnings"].append("Property %s of %s changes no geometry; no variants." % (sp["property"], c.Name))
            st["variants"].append(spec)
        for c in comps:
            _gltf_add_component(st, c, 0)
        if a.get("record_camera"):
            st["camera"] = w.findCamera()
        st["dynamic"] = a.get("dynamic_components", not names)
        if st["dynamic"]:
            # components created during the run (feeders, process modeling) join the recording at their first frame
            try:
                w.Components.OnAdd += _gltf_on_add
                st["handlers"].append("OnAdd")
            except Exception as ex:
                st["warnings"].append("Dynamic components are not recorded: %s" % ex)
            try:
                w.OnDynamicComponent += _gltf_on_add
                st["handlers"].append("OnDynamicComponent")
            except Exception:
                pass
        st["sample"] = _gltf_sample
        builtins._vcmcp_gltf = st
        rec = w.createComponent(_GLTF_RECORDER_NAME)
        st["ncomp"] = len(w.Components)
        b = rec.createBehavior(vb.vcBehaviorType.PYTHON_SCRIPT, "Recorder")
        b.Script = _GLTF_RECORDER
        p = rec.Properties.create(vc.vcPropertyType.REAL, "FPS")
        p.Value = fps
        p = rec.Properties.create(vc.vcPropertyType.REAL, "Duration")
        p.Value = float(a["duration_s"])
        st["geo"].flush()
    except Exception:
        try:
            st["geo"].close()
        except Exception:
            pass
        builtins._vcmcp_gltf = None
        raise
    return {"tracks": len(st["tracks"]), "meshes": len(st["meshes"]), "materials": len(st["materials"]),
            "triangles": st["triangles"], "frames": st["frames"], "variants": len(st["variants"]), "warnings": st["warnings"]}


def gltf_status(a):
    import builtins
    st = getattr(builtins, "_vcmcp_gltf", None)
    if not st:
        return {"active": False}
    return {"active": True, "frame": st["frame"], "frames": st["frames"], "tracks": len(st["tracks"])}


def gltf_finish(a):
    """Writes the recording (rec.json + rec.bin) after the run. Call before the reset."""
    import builtins
    import json
    import os
    st = getattr(builtins, "_vcmcp_gltf", None)
    if not st:
        raise ValueError("No glTF recording is active.")
    _gltf_unhook(st)
    work = st["work"]
    # dynamic components that appeared in the very last frame
    try:
        st["geo"].close()
    except Exception:
        pass
    tracks = []
    with open(os.path.join(work, "rec.bin"), "wb") as fh:
        for t in st["tracks"]:
            count = len(t["v"])
            if count == 0:
                continue
            d = {"key": t["key"], "comp": t["comp"], "node": t["node"], "mesh": t["mesh"],
                 "variants": {str(k): v for k, v in t["variants"].items()}, "start": t["start"], "count": count, "m": fh.tell()}
            t["m"].tofile(fh)
            d["v"] = fh.tell()
            fh.write(bytes(t["v"]))
            if t.get("light"):
                d["light"] = t["light"]
                d["light_props"] = t["light_props"]
            for i, spec in enumerate(st["variants"]):
                if spec["c"] is t["c"]:
                    d["variant_spec"] = i
            tracks.append(d)
        variants = []
        for spec in st["variants"]:
            variants.append({"component": spec["component"], "property": spec["property"], "values": [str(v) for v in spec["values"]],
                             "rec": fh.tell(), "count": len(spec["rec"])})
            fh.write(bytes(spec["rec"]))
        cam = None
        if len(st["cam"]):
            cam = {"offset": fh.tell(), "count": len(st["cam"]) // 6}
            st["cam"].tofile(fh)
    meta = {"fps": st["fps"], "frames": len(st["times"]), "times": [round(x, 5) for x in st["times"]], "materials": st["materials"],
            "meshes": st["meshes"], "tracks": tracks, "variants": variants, "camera": cam, "warnings": st["warnings"],
            "triangles": st["triangles"]}
    with open(os.path.join(work, "rec.json"), "w", encoding="utf-8") as fh:
        json.dump(meta, fh)
    return {"frames": len(st["times"]), "tracks": len(tracks), "dynamic": sum(1 for t in st["tracks"] if t["start"] > 0),
            "removed": sum(1 for t in st["tracks"] if t["end"] is not None)}


def gltf_cleanup(a):
    """Removes the recorder component and the recording state (also after errors). Call in the reset state."""
    import builtins
    st = getattr(builtins, "_vcmcp_gltf", None)
    if st:
        _gltf_unhook(st)
        try:
            st["geo"].close()
        except Exception:
            pass
    builtins._vcmcp_gltf = None
    removed = 0
    w = _world()
    while True:
        rec = w.findComponent(_GLTF_RECORDER_NAME)
        if rec is None:
            break
        rec.delete()
        removed += 1
    if a.get("layout_modified") is not None:
        try:
            w.LayoutModified = bool(a["layout_modified"])
        except Exception:
            pass
    return {"removed": removed}


# ---------------------------------------------------------------- Poses at an exact simulation time (vc_relpose at_time_s)
# Servo values advance only at scheduler events: a run paused from outside at t has no event at t, so joints of a running
# srv.move are read at an older state. A helper script waits for t inside the simulation and reads there.

_AT_TIME_NAME = "__MCP_AtTime"

_AT_TIME_SCRIPT = '''import vcCore as vc, builtins
comp = vc.getComponent()
async def OnRun():
    cfg = getattr(builtins, "_vcmcp_at_cfg", None)
    if not cfg:
        return
    await vc.delay(cfg["t"])
    sim = vc.getSimulation()
    sim.update()
    try:
        builtins._vcmcp_at_result = {"ok": builtins._vcmcp_lib["relpose"](cfg["args"]), "time": sim.SimTime}
    except Exception as ex:
        builtins._vcmcp_at_result = {"error": "%s: %s" % (type(ex).__name__, ex)}
'''


def relpose_at_prepare(a):
    """Reset state: creates the helper script component that reads the poses at exactly t."""
    import builtins
    relpose_at_cleanup({})
    t = float(a["at_time_s"])
    builtins._vcmcp_at_cfg = {"t": t, "args": {"a": a["a"], "b": a["b"]}}
    builtins._vcmcp_at_result = None
    c = _world().createComponent(_AT_TIME_NAME)
    b = c.createBehavior(vb.vcBehaviorType.PYTHON_SCRIPT, "AtTime")
    b.Script = _AT_TIME_SCRIPT
    return {"t": t}


def relpose_at_result(a):
    import builtins
    r = getattr(builtins, "_vcmcp_at_result", None)
    if not r:
        raise ValueError("No pose was read (did the simulation reach at_time_s?).")
    if r.get("error"):
        raise ValueError(r["error"])
    res = dict(r["ok"])
    res["at_time_s"] = round(r["time"], 4)
    return res


def relpose_at_cleanup(a):
    import builtins
    builtins._vcmcp_at_cfg = None
    w = _world()
    n = 0
    while True:
        c = w.findComponent(_AT_TIME_NAME)
        if c is None:
            break
        c.delete()
        n += 1
    if a.get("layout_modified") is not None:
        try:
            w.LayoutModified = bool(a["layout_modified"])
        except Exception:
            pass
    return {"removed": n}


# ---------------------------------------------------------------- Human poses (vc_human_pose)
# VC's human models (Human (Otto/Anna), Mannequin, ...) have one servo controller with joints named like their nodes
# (Pelvis, Spine, Chest, Neck, Head, R/LThigh, R/LCalf, R/LFoot, R/LArm, R/LArmTwist, R/LElbow, R/LForeArm, R/LWrist);
# the hand geometry sits on the wrist nodes. Boxes are built from the real mesh points, not from bounding boxes.

_HUMAN_PARTS = {"right_hand": "RWrist", "left_hand": "LWrist", "head": "Head", "pelvis": "Pelvis", "chest": "Chest",
                "right_forearm": "RForeArm", "left_forearm": "LForeArm", "right_foot": "RFoot", "left_foot": "LFoot"}


def _human_servo(c):
    for b in c.Behaviors:
        if "SERVO_CONTROLLER" in str(b.Type) and b.JointCount >= 10:
            return b
    raise ValueError("%s is not a human model (no servo controller with body joints)." % c.Name)


def _human_points(c, part):
    """Unique mesh points (node coordinates) of a body part (alias like right_hand or a node name)."""
    name = _HUMAN_PARTS.get(part, part)
    n = c if name == c.Name else c.findNode(name)
    if n is None:
        raise ValueError("Body part not found: %s. Aliases: %s; or a node name." % (part, ", ".join(sorted(_HUMAN_PARTS))))
    pts = set()
    for s in _gltf_node_sets(n):
        for p in s.Points:
            pts.add((round(p.X, 1), round(p.Y, 1), round(p.Z, 1)))
    return name, n, list(pts)


def _human_set(srv, values):
    srv.moveImmediate([float(v) for v in values])
    _sim_update()


def _human_joint_names(names, pose):
    low = {x.lower(): x for x in names}
    return [k if k in names else low.get(k.lower(), k) for k in (pose or {})]


def _human_values(srv, base, pose, warnings):
    names = [j.Name for j in srv.Joints]
    vals = list(base)
    for k, v in (pose or {}).items():
        if k not in names:
            low = {x.lower(): x for x in names}
            if k.lower() not in low:
                raise ValueError("Unknown joint %s. Joints: %s" % (k, ", ".join(names)))
            k = low[k.lower()]
        i = names.index(k)
        vals[i] = float(v)
    given = set(_human_joint_names(names, pose))
    for bad in _limit_violations(list(srv.Joints), vals):
        if bad["joint"] not in given:
            continue
        warnings.append("%s = %g is outside its limits %g..%g." % (bad["joint"], bad["value"], bad["min"], bad["max"]))
    return vals


def _human_transform(m, pts):
    N, O, A, P = m.N, m.O, m.A, m.P
    return [(N.X * x + O.X * y + A.X * z + P.X, N.Y * x + O.Y * y + A.Y * z + P.Y, N.Z * x + O.Z * y + A.Z * z + P.Z) for x, y, z in pts]


def _human_part_points(c, node, pts, frame):
    """Points of a part in the reference frame (person = the component's coordinate system, or world)."""
    m = node.WorldPositionMatrix
    if frame == "person":
        inv = vc.vcMatrix.new(c.WorldPositionMatrix)
        inv.invert()
        m = inv * m
    return _human_transform(m, pts)


def _human_box(wp):
    lo = [min(p[i] for p in wp) for i in range(3)]
    hi = [max(p[i] for p in wp) for i in range(3)]
    return {"min": [_r(v) for v in lo], "max": [_r(v) for v in hi], "size": [_r(hi[i] - lo[i]) for i in range(3)],
            "center": [_r((hi[i] + lo[i]) / 2) for i in range(3)]}


def _human_obstacles(spec):
    """Obstacles as forbidden boxes. edge {x, z, toward: '+x'|'-x', y_min, y_max}: beyond x (in the direction of 'toward')
    the parts must stay above z (e.g. reaching over a table or machine edge); box {min, max}: must stay outside."""
    big = 1e9
    out = []
    for i, o in enumerate(spec or []):
        name = o.get("name") or "obstacle %d" % (i + 1)
        if "edge" in o or ("x" in o and "z" in o):
            e = o.get("edge") or o
            x, z = float(e["x"]), float(e["z"])
            toward = str(e.get("toward") or "+x")
            lo = [x if toward == "+x" else -big, float(e.get("y_min", -big)), -big]
            hi = [x if toward == "-x" else big, float(e.get("y_max", big)), z]
            out.append({"name": name, "min": lo, "max": hi, "kind": "edge", "z": z})
        elif "min" in o and "max" in o:
            out.append({"name": name, "min": [float(v) for v in o["min"]], "max": [float(v) for v in o["max"]], "kind": "box"})
        else:
            raise ValueError("Obstacle %s: give edge {x, z, toward} or box {min, max}." % name)
    return out


def _human_check(wp, ob):
    """Depth of the deepest point inside the forbidden box (0 = outside) and, for an edge, the clearance above it."""
    lo, hi = ob["min"], ob["max"]
    depth = 0.0
    clearance = None
    for p in wp:
        inside = all(lo[i] <= p[i] <= hi[i] for i in range(3))
        if inside:
            d = min(min(p[i] - lo[i], hi[i] - p[i]) for i in range(3))
            depth = max(depth, d)
        if ob["kind"] == "edge" and lo[0] <= p[0] <= hi[0] and lo[1] <= p[1] <= hi[1]:
            c = p[2] - ob["z"]
            clearance = c if clearance is None else min(clearance, c)
    return depth, clearance


def human_pose(a):
    """Sets a human model to a joint pose (or several for a path), reports body part boxes from the real mesh points
    in the person's coordinate system and checks a motion path against obstacle edges/boxes; restores the pose after."""
    c = _comp(_need(a, "component"))
    srv = _human_servo(c)
    names = [j.Name for j in srv.Joints]
    original = [j.CurrentValue for j in srv.Joints]
    frame = (a.get("frame") or "person").lower()
    if frame not in ("person", "world"):
        raise ValueError("frame: person or world")
    parts = a.get("report") or ["right_hand", "left_hand", "head", "pelvis"]
    warnings = []
    cache = {}
    for part in parts:
        cache[part] = _human_points(c, part)
    keep = bool(a.get("keep_pose"))
    res = {"component": c.Name, "frame": frame, "joints": names}
    try:
        if a.get("pose") is not None or not a.get("path_check"):
            vals = _human_values(srv, original, a.get("pose"), warnings)
            _human_set(srv, vals)
            boxes = {}
            for part in parts:
                node_name, node, pts = cache[part]
                wp = _human_part_points(c, node, pts, frame)
                b = _human_box(wp) if wp else {"empty": "no geometry"}
                b["node"] = node_name
                b["points"] = len(wp)
                boxes[part] = b
            res["pose"] = {n: _r(v) for n, v in zip(names, vals) if abs(v) > 1e-9}
            res["parts"] = boxes
        pc = a.get("path_check")
        if pc:
            poses = pc.get("poses") or []
            if len(poses) < 2:
                raise ValueError("path_check.poses: at least two poses (joint values; missing joints keep their current value).")
            steps = max(2, int(pc.get("steps") or 20))
            check_parts = pc.get("parts") or parts
            for part in check_parts:
                if part not in cache:
                    cache[part] = _human_points(c, part)
            obstacles = _human_obstacles(pc.get("obstacles"))
            if not obstacles:
                raise ValueError("path_check.obstacles: e.g. [{\"edge\": {\"x\": 400, \"z\": 900, \"toward\": \"+x\"}}] or [{\"min\": [...], \"max\": [...]}].")
            key = [_human_values(srv, original, p, warnings) for p in poses]
            violations = []
            clear = {o["name"]: None for o in obstacles}
            track = {}
            for si in range(len(key) - 1):
                a0, a1 = key[si], key[si + 1]
                for k in range(steps + 1):
                    if si > 0 and k == 0:
                        continue
                    t = k / float(steps)
                    _human_set(srv, [x + (y - x) * t for x, y in zip(a0, a1)])
                    for part in check_parts:
                        node_name, node, pts = cache[part]
                        wp = _human_part_points(c, node, pts, frame)
                        if not wp:
                            continue
                        bx = _human_box(wp)
                        tr = track.setdefault(part, {"min": bx["min"], "max": bx["max"]})
                        tr["min"] = [min(u, v) for u, v in zip(tr["min"], bx["min"])]
                        tr["max"] = [max(u, v) for u, v in zip(tr["max"], bx["max"])]
                        for ob in obstacles:
                            depth, cl = _human_check(wp, ob)
                            if cl is not None:
                                prev = clear[ob["name"]]
                                if prev is None or cl < prev[0]:
                                    clear[ob["name"]] = (cl, part, si, t)
                            if depth > 0:
                                violations.append({"segment": si + 1, "t": round(t, 3), "part": part, "obstacle": ob["name"], "depth_mm": _r(depth)})
            res["path_check"] = {
                "ok": not violations, "segments": len(key) - 1, "steps_per_segment": steps,
                "violations": violations[:30], "violation_count": len(violations),
                "min_clearance_above_edges": {n: ({"mm": _r(v[0]), "part": v[1], "segment": v[2] + 1, "t": round(v[3], 3)} if v else None)
                                              for n, v in clear.items() if any(o["name"] == n and o["kind"] == "edge" for o in obstacles)},
                "swept_boxes": {p: {"min": [_r(x) for x in v["min"]], "max": [_r(x) for x in v["max"]]} for p, v in track.items()},
                "note": "Linear interpolation in joint space between the poses; t = 0..1 within a segment. A negative clearance or a "
                        "violation means the part dips below the edge."}
    finally:
        if not keep:
            try:
                _human_set(srv, original)
            except Exception:
                pass
    res["restored"] = not keep
    res["note"] = ("Person coordinates = the component's own coordinate system (origin on the floor at the person's position). "
                   if frame == "person" else "World coordinates. ") + "Boxes from the real mesh points of the body part (mm)."
    if warnings:
        res["warnings"] = sorted(set(warnings))
    return res


# ---------------------------------------------------------------- Human programs (vc_human)
# A sequence of steps (walk, turn, pose, grasp, release, work, wait) written as a component script into the human model.
# The motion keyframes (walk, walk with part, stand, carry, pick, place, work) are read from the model's own
# HumanExecutor routines (Default_*), so each human model moves with its own animation; the script interpolates them
# with closed Catmull-Rom splines (no kinks at the keyframes), eases poses in and out, fades the gait in and out, ties the
# gait phase to the distance walked (no sliding feet) and turns into curves while walking. Fallback without routines:
# a simple sine gait.

_HUMAN_SCRIPT_NAME = "McpHumanProgram"

_HUMAN_ROUTINES = {"walk": "Default_Walk", "walk_part": "Default_WalkWithPart", "stand": "Default_Stand",
                   "carry": "Default_StandWithPart", "pick": "Default_Pick", "place": "Default_Place",
                   "work": "Default_Work", "tool": "Default_StandWithTool", "walk_tool": "Default_WalkWithTool"}

# own poses on top of 'stand' (degrees; Pelvis in mm is corrected so the feet stay on the floor)
_HUMAN_EXTRA_POSES = {
    "reach_forward": {"Spine": 10, "RArm": 80, "LArm": 80, "RElbow": 10, "LElbow": 10},
    "reach_low": {"Spine": 55, "Neck": -15, "RArm": 65, "LArm": 65, "RElbow": 10, "LElbow": 10},
    "squat": {"RThigh": 95, "LThigh": 95, "RCalf": -125, "LCalf": -125, "RFoot": 30, "LFoot": 30, "Spine": 25,
              "RArm": 55, "LArm": 55},
}

_HUMAN_SCRIPT = r'''# vc_human program (MCP by Inasoft): runs the steps below during the simulation. Change it with vc_human.
import vcCore as vc, json, math
comp = vc.getComponent()
PROGRAM = json.loads(r"""__PROGRAM__""")
DT = PROGRAM["dt"]
NAMES = PROGRAM["joints"]
POSES = PROGRAM["poses"]
CYCLES = PROGRAM["cycles"]
held = []


def _servo():
    for b in comp.Behaviors:
        if "SERVO_CONTROLLER" in str(b.Type) and b.JointCount >= 10:
            return b


SRV = _servo()


def _smooth(u):
    u = max(0.0, min(1.0, u))
    return u * u * (3.0 - 2.0 * u)


def _cr(p0, p1, p2, p3, u):
    u2 = u * u
    return 0.5 * (2 * p1 + (p2 - p0) * u + (2 * p0 - 5 * p1 + 4 * p2 - p3) * u2 + (3 * p1 - p0 - 3 * p2 + p3) * u2 * u)


def _cycle(keys, phase):
    n = len(keys)
    if n == 1:
        return list(keys[0])
    x = (phase % 1.0) * n
    i = int(math.floor(x))
    u = x - i
    k0, k1, k2, k3 = keys[(i - 1) % n], keys[i % n], keys[(i + 1) % n], keys[(i + 2) % n]
    return [_cr(a, b, c, d, u) for a, b, c, d in zip(k0, k1, k2, k3)]


def _mix(a, b, w):
    return [x + (y - x) * w for x, y in zip(a, b)]


def _set(vals):
    SRV.moveImmediate([float(v) for v in vals])


def _now():
    return [j.CurrentValue for j in SRV.Joints]


def _xyh():
    m = comp.PositionMatrix
    return m.P.X, m.P.Y, math.degrees(math.atan2(m.N.Y, m.N.X)), m.P.Z


def _place(x, y, h, z):
    m = vc.vcMatrix.new()
    m.translateAbs(x, y, z)
    m.rotateRelZ(h)
    comp.PositionMatrix = m


def _angle(a):
    return (a + 180.0) % 360.0 - 180.0


async def _tween(target, t):
    start = _now()
    n = max(1, int(round(t / DT)))
    for k in range(1, n + 1):
        await vc.delay(t / n)
        _set(_mix(start, target, _smooth(k / float(n))))


def _base():
    return POSES["carry"] if held else POSES["stand"]


async def _turn(h_to, rate):
    x, y, h0, z = _xyh()
    d = _angle(h_to - h0)
    if abs(d) < 0.5:
        return
    t = abs(d) / rate
    n = max(1, int(round(t / DT)))
    keys = CYCLES["walk_part" if held else "walk"]
    for k in range(1, n + 1):
        await vc.delay(t / n)
        u = k / float(n)
        _place(x, y, h0 + d * _smooth(u), z)
        # small steps on the spot while turning
        if keys and abs(d) > 20:
            _set(_mix(_base(), _cycle(keys, u * abs(d) / 180.0), 0.35 * math.sin(math.pi * u)))


async def _walk(st):
    x0, y0, h0, z = _xyh()
    pts = [(x0, y0)] + [tuple(p[:2]) for p in st["points"]]
    seg = []
    for (ax, ay), (bx, by) in zip(pts, pts[1:]):
        L = math.hypot(bx - ax, by - ay)
        if L > 1e-6:
            seg.append((ax, ay, bx, by, L))
    total = sum(s[4] for s in seg)
    if total < 1e-6:
        return

    def at(s):
        s = max(0.0, min(total, s))
        for ax, ay, bx, by, L in seg:
            if s <= L:
                return ax + (bx - ax) * s / L, ay + (by - ay) * s / L
            s -= L
        return seg[-1][2], seg[-1][3]

    def heading(s):
        w = st["corner_mm"]
        ax, ay = at(s - w)
        bx, by = at(s + w)
        if math.hypot(bx - ax, by - ay) < 1e-6:
            ax, ay, bx, by = seg[0][0], seg[0][1], seg[0][2], seg[0][3]
        return math.degrees(math.atan2(by - ay, bx - ax))

    first = heading(0.0)
    if abs(_angle(first - h0)) > st["turn_in_place_deg"]:
        await _turn(first, st["turn_rate"])
        x0, y0, h0, z = _xyh()
    keys = CYCLES["walk_part" if held else "walk"]
    speed = st["speed"]
    # ease in and out over 'ramp' seconds each: time = distance / speed + ramp
    ramp = min(st["ramp_s"], total / speed)
    t_total = total / speed + ramp
    n = max(1, int(math.ceil(t_total / DT)))
    stride = st["stride_mm"]
    hd = h0
    for k in range(1, n + 1):
        await vc.delay(t_total / n)
        t = t_total * k / float(n)
        # speed profile: ease in and out over 'ramp' (distance = integral of the profile)
        if ramp > 0 and t < ramp:
            s = speed * t * t / (2 * ramp)
        elif ramp > 0 and t > t_total - ramp:
            r = t_total - t
            s = total - speed * r * r / (2 * ramp)
        else:
            s = speed * (t - ramp / 2.0) if ramp > 0 else speed * t
        s = max(0.0, min(total, s))
        x, y = at(s)
        hd = hd + _angle(heading(s) - hd) * min(1.0, st["turn_follow"] * (t_total / n))
        _place(x, y, hd, z)
        amp = min(1.0, t / ramp, (t_total - t) / ramp) if ramp > 0 else 1.0
        if keys:
            _set(_mix(_base(), _cycle(keys, s / stride), _smooth(amp)))
        else:
            ph = 2 * math.pi * s / stride
            v = list(_base())
            th = 20 * math.sin(ph) * amp
            for nm, val in (("RThigh", th), ("LThigh", -th), ("RCalf", -35 * max(0.0, math.cos(ph)) * amp),
                            ("LCalf", -35 * max(0.0, -math.cos(ph)) * amp)):
                if nm in NAMES:
                    v[NAMES.index(nm)] = val
            _set(v)
    _set(_base())
    if st.get("rz") is not None:
        await _turn(float(st["rz"]), st["turn_rate"])


def _world():
    return vc.getWorld()


def _hand_point(hand):
    pts = []
    for nm, off in PROGRAM["hands"].items():
        if hand == "both" or hand == nm:
            node = comp.findNode(off["node"])
            if node is None:
                continue
            m = node.WorldPositionMatrix
            o = off["offset"]
            pts.append((m.N.X * o[0] + m.O.X * o[1] + m.A.X * o[2] + m.P.X,
                        m.N.Y * o[0] + m.O.Y * o[1] + m.A.Y * o[2] + m.P.Y,
                        m.N.Z * o[0] + m.O.Z * o[1] + m.A.Z * o[2] + m.P.Z))
    if not pts:
        return None
    return [sum(p[i] for p in pts) / len(pts) for i in range(3)]


def _grasp(st):
    part = _world().findComponent(st["part"])
    if part is None:
        print("vc_human %s: part %s not found at t=%.2f" % (comp.Name, st["part"], vc.getSimulation().SimTime))
        return
    vc.getSimulation().update()
    hand = st.get("hand") or "both"
    node = comp.findNode(PROGRAM["hands"]["left" if hand == "left" else "right"]["node"])
    keep = part.WorldPositionMatrix
    if st.get("snap", True):
        target = _hand_point(hand)
        bb = part.BoundingBox
        c = bb.Center
        m = keep
        cw = (m.N.X * c.X + m.O.X * c.Y + m.A.X * c.Z + m.P.X, m.N.Y * c.X + m.O.Y * c.Y + m.A.Y * c.Z + m.P.Y,
              m.N.Z * c.X + m.O.Z * c.Y + m.A.Z * c.Z + m.P.Z)
        if target is not None:
            keep = vc.vcMatrix.new(keep)
            keep.translateAbs(target[0] - cw[0], target[1] - cw[1], target[2] - cw[2])
    carry = PROGRAM.get("carry")
    if hand == "both" and st.get("snap", True) and carry:
        # held between the palms as in the carry pose: upright, its turn about Z relative to the person kept
        person = comp.WorldPositionMatrix
        inv_p = vc.vcMatrix.new(person)
        inv_p.invert()
        yaw = (inv_p * part.WorldPositionMatrix).WPR.Z
        mid = vc.vcMatrix.new()
        mid.WPR = vc.vcVector.new(0, 0, yaw)
        mid.P = vc.vcVector.new(*carry["mid"])
        c = part.BoundingBox.Center
        neg = vc.vcMatrix.new()
        neg.P = vc.vcVector.new(-c.X, -c.Y, -c.Z)
        wrist = vc.vcMatrix.new()
        wrist.WPR = vc.vcVector.new(*carry["wrist_wpr"])
        wrist.P = vc.vcVector.new(*carry["wrist_p"])
        wrist.invert()
        node.attachChild(part)
        part.PositionMatrix = wrist * mid * neg
        held.append(part)
        return
    node.attachChild(part)
    inv = node.WorldPositionMatrix
    inv.invert()
    part.PositionMatrix = inv * keep
    held.append(part)


def _release(st):
    names = st.get("part")
    parts = [p for p in held if not names or p.Name == names]
    onto = _world().findComponent(st["onto"]) if st.get("onto") else None
    for p in parts:
        keep = p.WorldPositionMatrix
        if st.get("at") is not None:
            keep = vc.vcMatrix.new(keep)
            a = st["at"]
            keep.translateAbs(a[0] - keep.P.X, a[1] - keep.P.Y, a[2] - keep.P.Z)
        if onto is not None:
            onto.attachChild(p)
            inv = onto.WorldPositionMatrix
            inv.invert()
            p.PositionMatrix = inv * keep
        else:
            _world().attachChild(p)
            p.PositionMatrix = keep
        held.remove(p)


async def _work(st):
    keys = CYCLES.get("work") or [POSES["stand"]]
    period = PROGRAM["work_period_s"]
    # easing in and out is part of time_s
    blend = min(0.5, float(st["time_s"]) / 4.0)
    t_total = float(st["time_s"]) - 2 * blend
    await _tween(_cycle(keys, 0.0), blend)
    n = max(1, int(round(t_total / DT)))
    for k in range(1, n + 1):
        await vc.delay(t_total / n)
        _set(_cycle(keys, (t_total * k / n) / period))
    await _tween(_base(), blend)


async def OnRun():
    if SRV is None:
        print("vc_human %s: no servo controller with body joints" % comp.Name)
        return
    sim = vc.getSimulation()
    if PROGRAM.get("start_s"):
        await vc.delay(PROGRAM["start_s"])
    for rep in range(max(1, int(PROGRAM.get("repeat", 1)))):
        for i, st in enumerate(PROGRAM["steps"]):
            kind = st["type"]
            if kind == "walk":
                await _walk(st)
            elif kind == "turn":
                await _turn(float(st["rz"]), st["turn_rate"])
            elif kind == "pose":
                await _tween(st["values"], float(st["time_s"]))
            elif kind == "wait":
                await vc.delay(float(st["time_s"]))
            elif kind == "work":
                await _work(st)
            elif kind == "grasp":
                _grasp(st)
            elif kind == "release":
                _release(st)
            if PROGRAM.get("trace"):
                print("vc_human %s: step %d %s done at t=%.3f" % (comp.Name, i + 1, kind, sim.SimTime))
    print("vc_human %s: program finished at t=%.3f" % (comp.Name, sim.SimTime))
'''


def _human_routine_keys(c, names):
    """Keyframes (joint vectors) and cycle times of the human's Default_* routines; {} if the model has none."""
    out = {}
    ex = None
    for b in c.Behaviors:
        if "ROBOT_EXECUTOR" in str(b.Type):
            ex = b
            break
    if ex is None:
        return out
    try:
        routines = {r.Name: r for r in ex.Program.Routines}
    except Exception:
        return out

    def collect(stmts, acc):
        for s in stmts:
            t = str(s.Type).split(".")[-1]
            if t == "JOINT_MOTION":
                try:
                    vals = [float(v) for v in s.Positions[0].JointValues]
                    if len(vals) == len(names):
                        acc.append((vals, float(getattr(s, "CycleTime", 0.2) or 0.2)))
                except Exception:
                    pass
            for sc in getattr(s, "Scopes", None) or []:
                collect(list(sc.Statements), acc)

    for key, rname in _HUMAN_ROUTINES.items():
        r = routines.get(rname)
        if r is None:
            continue
        acc = []
        collect(list(r.Statements), acc)
        if acc:
            out[key] = acc
    return out


def _human_feet_floor(c, srv, names, vals, cache):
    """Pelvis correction (mm) so the lowest foot point stays at the height it has in the zero pose."""
    if "Pelvis" not in names:
        return vals
    if "feet" not in cache:
        cache["feet"] = [_human_points(c, p) for p in ("right_foot", "left_foot")]
        _human_set(srv, [0.0] * len(names))
        cache["floor"] = min(min(p[2] for p in _human_part_points(c, n, pts, "person")) for _, n, pts in cache["feet"])
    _human_set(srv, vals)
    low = min(min(p[2] for p in _human_part_points(c, n, pts, "person")) for _, n, pts in cache["feet"])
    v = list(vals)
    v[names.index("Pelvis")] += cache["floor"] - low
    return v


def _human_hand_offsets(c, srv, names):
    """Hand centre (mesh points) in the wrist node's frame, for snapping a grasped part between the hands."""
    out = {}
    for side, part in (("right", "right_hand"), ("left", "left_hand")):
        try:
            node_name, node, pts = _human_points(c, part)
        except ValueError:
            continue
        if not pts:
            continue
        ctr = [sum(p[i] for p in pts) / len(pts) for i in range(3)]
        out[side] = {"node": node_name, "offset": [_r(v) for v in ctr]}
    return out


def _human_carry_frame(c, srv, carry_pose, hands):
    """In the carry pose: right wrist pose and the point between the palms, both in the person's frame (None if unknown)."""
    if "right" not in hands or "left" not in hands:
        return None
    _human_set(srv, carry_pose)
    inv = vc.vcMatrix.new(c.WorldPositionMatrix)
    inv.invert()
    pts = []
    wrist = None
    for side in ("right", "left"):
        node = c.findNode(hands[side]["node"])
        if node is None:
            return None
        m = inv * node.WorldPositionMatrix
        if side == "right":
            wrist = m
        pts.append(_human_transform(m, [tuple(hands[side]["offset"])])[0])
    mid = [_r((pts[0][i] + pts[1][i]) / 2.0) for i in range(3)]
    return {"mid": mid, "wrist_p": [_r(wrist.P.X), _r(wrist.P.Y), _r(wrist.P.Z)],
            "wrist_wpr": [_r(wrist.WPR.X), _r(wrist.WPR.Y), _r(wrist.WPR.Z)]}


def _human_xy(v, what):
    if not isinstance(v, (list, tuple)) or len(v) < 2:
        raise ValueError("%s: [x, y] in mm (world)." % what)
    return [float(v[0]), float(v[1])]


def human_program(a):
    """vc_human: writes, shows or removes the motion program of a human model (component script McpHumanProgram)."""
    import json
    c = _comp(_need(a, "component"))
    srv = _human_servo(c)
    action = (a.get("action") or "set").lower()
    script = None
    for b in c.Behaviors:
        if b.Name == _HUMAN_SCRIPT_NAME:
            script = b
    if action == "delete":
        if script is None:
            return {"component": c.Name, "deleted": False, "note": "No vc_human program in this human."}
        script.delete()
        _world().LayoutModified = True
        return {"component": c.Name, "deleted": True}
    names = [j.Name for j in srv.Joints]
    original = [j.CurrentValue for j in srv.Joints]
    keys = _human_routine_keys(c, names)
    if action == "poses":
        return {"component": c.Name, "from_model": sorted(keys), "own": sorted(_HUMAN_EXTRA_POSES),
                "note": "Poses for steps of type pose: these names, or joint values {Joint: degrees} on top of 'stand'. "
                        "walk/walk_part/work are motion cycles, used automatically."}
    if action == "get":
        if script is None:
            return {"component": c.Name, "program": None}
        txt = script.Script
        i = txt.find('r"""') + 4
        j = txt.find('"""', i)
        try:
            prog = json.loads(txt[i:j])
        except Exception:
            prog = None
        return {"component": c.Name, "program": prog and prog.get("request"), "timeline": prog and prog.get("timeline")}
    if action not in ("set", "plan"):
        raise ValueError("action: set (default), plan, get, poses, delete")
    steps_in = a.get("steps")
    if not isinstance(steps_in, list) or not steps_in:
        raise ValueError("steps: a list, e.g. [{\"type\": \"walk\", \"to\": [2000, 0]}, {\"type\": \"pose\", \"pose\": \"pick\"}, "
                         "{\"type\": \"grasp\", \"part\": \"Box\"}, {\"type\": \"walk\", \"to\": [4000, 1000], \"rz\": 90}, "
                         "{\"type\": \"release\", \"onto\": \"Table\"}]")
    warnings = []
    props = {p.Name: p for p in c.Properties}

    def prop(n, d):
        try:
            return float(props[n].Value) if n in props else d
        except Exception:
            return d

    height = prop("HumanHeight", 1750.0)
    move_speed = float(a.get("speed") or prop("MoveSpeed", 1200.0))
    loaded_speed = float(a.get("speed_loaded") or prop("MoveSpeedLoaded", min(move_speed, 1000.0)))
    turn_rate = float(a.get("turn_speed") or prop("TurnSpeed", 180.0))
    dt = float(a.get("dt") or 0.04)
    zero = [0.0] * len(names)
    cache = {}
    poses = {}
    try:
        for k in ("stand", "carry", "pick", "place", "tool"):
            if k in keys:
                poses[k] = _human_feet_floor(c, srv, names, keys[k][0][0], cache)
        poses.setdefault("stand", zero)
        if "carry" not in poses:
            v = list(poses["stand"])
            for n, val in (("RArm", 10), ("LArm", 10), ("RElbow", 75), ("LElbow", 75)):
                if n in names:
                    v[names.index(n)] = val
            poses["carry"] = v

        def resolve(p, where):
            if isinstance(p, str):
                if p in poses:
                    return poses[p]
                if p in _HUMAN_EXTRA_POSES:
                    p = _HUMAN_EXTRA_POSES[p]
                else:
                    raise ValueError("%s: unknown pose '%s'. Poses: %s, or {Joint: degrees}." %
                                     (where, p, ", ".join(sorted(set(poses) | set(_HUMAN_EXTRA_POSES)))))
            if not isinstance(p, dict):
                raise ValueError("%s: pose is a name or {Joint: degrees}." % where)
            v = list(poses["stand"])
            low = {n.lower(): n for n in names}
            for k, val in p.items():
                n = low.get(str(k).lower())
                if n is None:
                    raise ValueError("%s: unknown joint %s. Joints: %s" % (where, k, ", ".join(names)))
                v[names.index(n)] = float(val)
            return _human_feet_floor(c, srv, names, v, cache)

        extra = {k: resolve(k, "pose") for k in _HUMAN_EXTRA_POSES}
        hands = _human_hand_offsets(c, srv, names)
        carry = _human_carry_frame(c, srv, poses["carry"], hands)
    finally:
        _human_set(srv, original)
    poses.update(extra)
    cycles = {}
    for k in ("walk", "walk_part", "work"):
        if k in keys and len(keys[k]) >= 2:
            cycles[k] = [v for v, _ in keys[k]]
    if "walk" not in cycles:
        warnings.append("The model has no Default_Walk routine: a simple sine gait is used.")
    if "walk_part" not in cycles and "walk" in cycles:
        # carrying: legs of the walk cycle, arms of the carry pose
        arm = [i for i, n in enumerate(names) if n[1:] in ("Arm", "ArmTwist", "Elbow", "ForeArm", "Wrist")]
        cycles["walk_part"] = [[poses["carry"][i] if i in arm else v[i] for i in range(len(v))] for v in cycles["walk"]]
    work_period = sum(t for _, t in keys.get("work", [])) or 3.0
    m = c.PositionMatrix
    x, y = m.P.X, m.P.Y
    h = math.degrees(math.atan2(m.N.Y, m.N.X))
    holding = False
    t = float(a.get("start_s") or 0.0)
    steps, timeline = [], []
    parent = c.Parent
    if parent is not None and getattr(parent, "Name", None) not in (None, "", _world().Name) and isinstance(parent, vc.vcComponent):
        warnings.append("%s is attached to %s: walk targets are in its parent's coordinates." % (c.Name, parent.Name))
    for i, s in enumerate(steps_in):
        where = "step %d" % (i + 1)
        if not isinstance(s, dict) or "type" not in s:
            raise ValueError("%s: {\"type\": walk|turn|pose|grasp|release|work|wait, ...}" % where)
        kind = str(s["type"]).lower()
        st = {"type": kind}
        t0 = t
        if kind == "walk":
            pts = [_human_xy(p, where + " via") for p in (s.get("via") or [])]
            if s.get("to") is None:
                raise ValueError(where + ": walk needs 'to': [x, y].")
            pts.append(_human_xy(s["to"], where + " to"))
            speed = float(s.get("speed") or (loaded_speed if holding else move_speed))
            if speed <= 0:
                raise ValueError(where + ": speed > 0")
            st.update({"points": pts, "speed": speed, "turn_rate": turn_rate, "rz": s.get("rz"),
                       "ramp_s": float(s.get("ramp_s", 0.6)), "corner_mm": float(s.get("corner_mm", 300.0)),
                       "turn_in_place_deg": float(s.get("turn_in_place_deg", 60.0)), "turn_follow": 6.0,
                       # stride (two steps) grows with the speed, about 0.8 x body height at a normal pace
                       "stride_mm": float(s.get("stride_mm") or height * 0.8 * (0.75 + 0.25 * min(2.0, speed / 1200.0)))})
            length = 0.0
            px, py = x, y
            first = None
            for qx, qy in pts:
                L = math.hypot(qx - px, qy - py)
                if L > 1e-6 and first is None:
                    first = math.degrees(math.atan2(qy - py, qx - px))
                length += L
                px, py = qx, qy
            if first is not None and abs((first - h + 180) % 360 - 180) > st["turn_in_place_deg"]:
                t += abs((first - h + 180) % 360 - 180) / turn_rate
            ramp = min(st["ramp_s"], length / speed) if length > 0 else 0
            t += length / speed + ramp  # easing in and out adds one ramp
            if pts:
                if first is not None:
                    lx, ly = (pts[-2] if len(pts) > 1 else [x, y])
                    h = math.degrees(math.atan2(pts[-1][1] - ly, pts[-1][0] - lx))
                x, y = pts[-1]
            if s.get("rz") is not None:
                t += abs((float(s["rz"]) - h + 180) % 360 - 180) / turn_rate
                h = float(s["rz"])
            if length > 15000:
                warnings.append("%s: %.0f m in one walk; a navigation mesh with obstacles: vc_navigation." % (where, length / 1000))
            timeline.append({"step": i + 1, "type": kind, "from_s": round(t0, 2), "to_s": round(t, 2), "length_mm": round(length),
                             "end": [round(x), round(y)], "speed": speed})
        elif kind == "turn":
            if s.get("rz") is None:
                raise ValueError(where + ": turn needs 'rz' (heading in degrees, world).")
            st.update({"rz": float(s["rz"]), "turn_rate": turn_rate})
            t += abs((float(s["rz"]) - h + 180) % 360 - 180) / turn_rate
            h = float(s["rz"])
            timeline.append({"step": i + 1, "type": kind, "from_s": round(t0, 2), "to_s": round(t, 2), "rz": h})
        elif kind == "pose":
            p = s.get("pose") if s.get("pose") is not None else s.get("joints")
            if p is None:
                raise ValueError(where + ": pose needs 'pose' (name or {Joint: degrees}).")
            if isinstance(p, str) and p in poses:
                vals = poses[p]
            else:
                try:
                    vals = resolve(p, where)
                finally:
                    _human_set(srv, original)
            st.update({"values": [round(v, 3) for v in vals], "time_s": float(s.get("time_s", 0.6))})
            t += st["time_s"]
            timeline.append({"step": i + 1, "type": kind, "pose": p if isinstance(p, str) else "joints", "from_s": round(t0, 2), "to_s": round(t, 2)})
        elif kind in ("wait", "work"):
            st["time_s"] = float(s.get("time_s") or 0)
            if st["time_s"] <= 0:
                raise ValueError(where + ": %s needs time_s > 0." % kind)
            t += st["time_s"]
            timeline.append({"step": i + 1, "type": kind, "from_s": round(t0, 2), "to_s": round(t, 2)})
        elif kind == "grasp":
            if not s.get("part"):
                raise ValueError(where + ": grasp needs 'part' (component name).")
            if _world().findComponent(s["part"]) is None:
                warnings.append("%s: %s is not in the layout now (fine if it is created during the run)." % (where, s["part"]))
            hand = str(s.get("hand") or "both").lower()
            if hand not in ("both", "right", "left"):
                raise ValueError(where + ": hand = both, right or left.")
            st.update({"part": s["part"], "hand": hand, "snap": bool(s.get("snap", True))})
            holding = True
            timeline.append({"step": i + 1, "type": kind, "part": s["part"], "at_s": round(t, 2)})
        elif kind == "release":
            if s.get("onto") and _world().findComponent(s["onto"]) is None:
                raise ValueError("%s: component %s not found." % (where, s["onto"]))
            st.update({"part": s.get("part"), "onto": s.get("onto"), "at": s.get("at")})
            holding = False
            timeline.append({"step": i + 1, "type": kind, "at_s": round(t, 2), "onto": s.get("onto")})
        else:
            raise ValueError("%s: unknown type %s (walk, turn, pose, grasp, release, work, wait)." % (where, kind))
        steps.append(st)
    if holding and not any(s["type"] == "release" for s in steps):
        warnings.append("The program grasps a part and never releases it: it stays in the hand (VC's reset puts it back).")
    if steps and steps[0]["type"] == "grasp":
        warnings.append("Grasp as the first step: the hands are in the stand pose; a pose 'pick' before it looks natural.")
    program = {"dt": dt, "joints": names, "poses": {k: [round(x_, 3) for x_ in v] for k, v in poses.items()},
               "cycles": {k: [[round(x_, 3) for x_ in v] for v in vs] for k, vs in cycles.items()},
               "work_period_s": work_period, "hands": hands, "carry": carry, "steps": steps, "start_s": float(a.get("start_s") or 0),
               "repeat": int(a.get("repeat") or 1), "trace": bool(a.get("trace")), "request": steps_in, "timeline": timeline}
    res = {"component": c.Name, "duration_s": round(t - float(a.get("start_s") or 0), 2), "end_s": round(t, 2),
           "timeline": timeline, "motion_source": "model routines (%s)" % ", ".join(sorted(keys)) if keys else "built-in sine gait",
           "speeds": {"walk": move_speed, "loaded": loaded_speed, "turn_deg_s": turn_rate}}
    if action == "plan":
        res["note"] = "Plan only; nothing was written. action=set writes the program."
    else:
        src = _HUMAN_SCRIPT.replace("__PROGRAM__", json.dumps(program).replace('"""', '\\"\\"\\"'))
        created = script is None
        if created:
            script = c.createBehavior(vb.vcBehaviorType.PYTHON_SCRIPT, _HUMAN_SCRIPT_NAME)
        elif script.Script == src:
            script.Script = src + "\n"
        script.Script = src
        _world().LayoutModified = True
        res["script"] = _HUMAN_SCRIPT_NAME
        res["created"] = created
        res["note"] = ("Runs from t=%s s when the simulation starts (vc_simulation_run). The motion keyframes come from the "
                       "model; poses ease in and out, the gait follows the distance walked. Grasped parts hang on the "
                       "wrist node and move with the hand; VC's reset puts them back. Messages: vc_get_messages contains='vc_human'."
                       % (a.get("start_s") or 0))
    if warnings:
        res["warnings"] = warnings
    return res
