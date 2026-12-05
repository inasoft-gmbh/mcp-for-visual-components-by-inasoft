# Visual Components - Python recipes for vc_run_python

All examples were run in VC 5.1 through this interface. The server also runs in VC 5.2 (vc_get_info shows the version);
the API used here is the same, but details marked "tested" were verified in 5.1. If something behaves differently in
another version, check it with `vc_python_api` or a short test instead of trusting the recipe.
Lengths in mm, angles in degrees. Look up anything unknown with `vc_python_api` (returns signatures); do not guess.

## Basics and pitfalls

```python
import vcCore as vc
app = vc.getApplication()
world = app.WorldManager.ActiveWorld      # NOT vc.getWorld(): that fails here
sim = vc.getSimulation()                  # sim.SimTime, sim.IsRunning
comp = world.findComponent("Name")        # None if it does not exist
for c in world.Components: print(c.Name)
```

- `print()` output and the variable `result` are returned as the response. Variables persist between calls, except the
  helpers `vec`/`mat`, which are set again before every call (protected names `_vc_vec`/`_vc_mat`).
- Always start the simulation with the tools `vc_simulation` / `vc_simulation_run`, not with `sim.start()`: the tools save
  the initial state first. Without that saved state, a reset moves the components to the origin.
- Change the layout only while the simulation is reset (time 0). Changes made during a pause are undone by the next reset.
- The code blocks the VC user interface. No `time.sleep`, no waiting for simulation time: use `vc_simulation_run` for that.
- Calls that need a running simulation (e.g. `controller.move()`, `moveJoint`, `delay`) fail here.
  Instead, set the joints directly (`joint.CurrentValue = ...`) or create a robot program and simulate it.
- Enum values have different names than in old VC 4 scripts (e.g. `vcStatementType.JOINT_MOTION`, not `PTP`).
  Available values: `[n for n in dir(vx.vcStatementType) if not n.startswith('_')]`.
- After geometry changes call `comp.rebuild()`, after position changes `comp.update()`; to refresh the display `app.render()`.
- Modules: `vcCore`, `vcBehaviors`, `vcFeatures`, `vcGeometry`, `vcRobotics`, `vcRobotics2`, `vcExecutor`, `vcExecutor2`, `vcProcessModel`.
- Predefined in every vc_run_python call: `vc`, `app`, `world` (set again before each call, also after a reset), and the helpers
  `vec(x, y, z)`, `mat(x, y, z, rx, ry, rz)`. ResourceWarning/DeprecationWarning are hidden (`show_warnings=true` shows them).
- Without Python: `vc_props` reads/writes many properties of many components in one call (component references by name),
  `vc_bounds` gives world boxes (no items = all components), `vc_relpose` the pose of B in A (`Robot/flange`, `Robot/TOOL[1]`,
  nodes, frame features).
- In COMPONENT scripts (PythonScript behaviours) use `vc.getWorld()` / `vc.getComponent()`, not `app.WorldManager.ActiveWorld`
  ("This script is tied to a specific World"); only `async def OnRun()` is scheduled, wait with `await vc.delay(s)`.
  vcMatrix has no constructor there: `m = comp.PositionMatrix; m.identity(); m.translateAbs(x, y, z); comp.PositionMatrix = m`.
- `translateAbs()` ADDS in world axes; call `identity()` first for an absolute position.
- Feature dimensions (`Length`, `Width`, `Height`, `Expression`) are expression properties: set STRINGS (`b.Length.Value = "100"`).
  Expression functions are case-sensitive: `Tx, Ty, Tz, Rx, Ry, Rz, Sx, Sy, Sz` (`TX(100)` is silently ignored).
  See "Feature expressions" below for the supported math.
- `vcColor` values are floats 0..1: `vc.vcColor.new(0.8, 0.1, 0.1, 1.0)`; an int alpha (`..., 1)`) fails. Easier:
  `vc_materials action=create color=[0.8,0.1,0.1] opacity=0.5` or a colour directly in `vc_primitives`.
- `BoundingBox` has `Center` / `HalfDiagonal`, no Min/Max; it can be stale right after copying geometry (compute from points).
- Properties of behaviours and statements: iterate `obj.Properties` and set `.Value`; setting the attribute directly can fail.
- Feature names must be unique within a component. `quelle.cloneGeometrySets(ziel, offset)` copies FROM quelle TO ziel.
- `vcDof` limits and names only via `dof.Properties` as strings (`"0"`, `"110"`); `dof.MinLimit = 0` raises "has no setter".
- Some methods need a licence: `vcTriangleSet.getPointPositions()` -> "No license for Robotics API"; `.Points` works.
- Changing a script while the simulation is paused broke VC's script scheduler ("Invalid use of schedule"); the server now
  resets first and cleans the scheduler on every reset (`vc_simulation action=repair_scheduler` by hand).

## Modeling a component (block, properties, material)

```python
import vcCore as vc, vcFeatures as vf, vcBehaviors as vb
app = vc.getApplication(); world = app.WorldManager.ActiveWorld
comp = world.createComponent("Box1")
blk = comp.RootFeature.create(vf.vcFeatureType.BLOCK, "Block")
# Dimensions are expressions: set them as text through Properties (blk.Length = 400 does NOT work)
blk.Properties["Length"].Value = "400"
blk.Properties["Width"].Value = "300"
blk.Properties["Height"].Value = "200"
comp.rebuild()

comp.NodeMaterial = app.findMaterial("red") or app.createMaterial("MyRed")
p = comp.Properties.create(vc.vcPropertyType.REAL, "Weight"); p.Value = 12.5   # BOOL, INT, REAL, STRING, VECTOR, MATRIX, URI ...
sig = comp.createBehavior(vb.vcBehaviorType.BOOLEAN_SIGNAL, "Ready")
```

Other primitives: `vcFeatureType.CYLINDER`, `CONE`, `SPHERE`, `WEDGE`, `PLANE`, `TEXT`; operations: `TRANSFORM`, `EXTRUDE`,
`REVOLVE`, `LINEAR_CLONE`, `ANGULAR_CLONE`, `MIRROR`, `BOOLEAN`, `SWITCH`. Child features: `feature.create(typ, name)` on the parent feature.
Available properties of a feature: `[p.Name for p in feature.Properties]`.

Many primitives at once: `vc_primitives` instead of helper functions (tested):

```json
{"component": "Slicer", "position": [2000, 0, 0], "replace": true,
 "groups": [{"name": "Chute", "pose": {"z": 900, "ry": 15}}],
 "primitives": [
   {"type": "box", "name": "Frame", "size": [800, 600, 850], "color": "#808080"},
   {"type": "box", "name": "ChuteFloor", "group": "Chute", "size": [600, 300, 5], "color": [0.9, 0.9, 0.9]},
   {"type": "cylinder", "name": "Roller", "group": "Chute", "radius": 25, "height": 300, "axis": "y", "pose": [250, 0, 30]},
   {"type": "text", "name": "Label", "text": "SLICER", "size": 80, "pose": {"x": -380, "y": -301, "z": 600, "rx": 90}}]}
```

Box and upright cylinder poses are the centre of the bottom face, spheres and lying cylinders (`axis: "x"|"y"`, rollers)
the centre (`anchor: "bottom"|"center"|"corner"` to change); group poses apply to all its primitives; re-run with
`replace: true` after changes.

Primitive properties (VC 5.1): BLOCK `Length` (x), `Width` (y), `Height` (z), origin at a corner; CYLINDER `Radius`, `Height`,
`Sections` (default 12), axis z from the base centre; CONE `BottomRadius`, `TopRadius`, `Height`; SPHERE `Radius` around the
origin; TRANSFORM `Expression` (e.g. `"Tx(500).Ry(15)"`).

TEXT feature (tested): properties `Text` (an EXPRESSION: literal text needs double quotes, `'"Hello"'`), `Size` (letter height
in mm). The text lies flat in the local XY plane, reads along +X, letters point to +Y, no thickness, visible from +Z.
Standing text facing -Y: `rx=90`; facing +X: `rx=90, rz=90`.

Bounding boxes of single features or nodes (world, mm): `vc_bounds items=["Comp/Feature", "Comp/Node"]`; for components
it counts only visible geometry. After `attachChild` / moving features the box follows the feature.

## Feature expressions (tested in VC 5.1)

Unknown functions make the WHOLE expression invalid without an error (the value becomes 0); `vc_feature`,
`vc_primitives` and `vc_parametrize` check expressions before setting them.

- Works: `+ - * /`, parentheses, `sin cos tan asin acos atan atan2 sinh cosh tanh` (RADIANS: `sin(30*3.14159265/180)`),
  `sqrt abs min(a,b) max(a,b) pow(a,b) exp log` (natural) `log10 floor ceil round mod(a,b)`, comparisons `> < == !=`,
  `&& || !` (also `and`/`or`), ternary `cond ? a : b`, numbers like `1e3`, component properties by name.
- Pitfalls: `10/4` = 2 (two integers divide as integers; write `10.0/4`), `%` works only with integers (`7%3` = 1,
  `7.5%2` is invalid; use `mod(7.5, 2)` = 1.5), `^` is a bitwise XOR (`2^3` = 1; use `pow(2, 3)`), `round(-2.5)` = -2.
- Not available: `if()` (use `?:`), `fmod` (use `mod`), `ln`, `int`, `trunc`, `sign`, `hypot`, `clamp`, `deg`, `rad`,
  constants `pi`/`PI`/`E`, `**`, `min`/`max` with three arguments (nest them).

## Materials

`vc_materials action=create color=[0.2,0.4,0.8] opacity=0.6` (name optional: then named after the colour, e.g.
`mcp_3366cc_o60`), `action=replace from="OldGrey" to="#c0c0c0"` changes the material on all nodes and features of all
components (or `components=[...]`). Material with opacity 0 was reported to be drawn black; use a small value such as 0.05.

## Positioning

```python
m = vc.vcMatrix.new()
m.translateAbs(-2000, 1500, 0)
m.rotateRelZ(30)
comp.PositionMatrix = m          # relative to the parent node; for free components = world
comp.update()
p = comp.WorldPositionMatrix.P   # p.X, p.Y, p.Z ; rotation: comp.WorldPositionMatrix.WPR
```

Simpler: tool `vc_set_transform`.

## Connecting components

Tool `vc_connect` (docks component_b onto component_a). In Python:

```python
out_if = c1.findBehavior("OutInterface"); in_if = c2.findBehavior("InInterface")
if in_if.canConnect(out_if):
    in_if.connect(out_if)        # connects only logically, moves nothing
```

`world.connectComponents(a, b)` returns True but does not connect the conveyor interfaces: do not use it.
Signals: `sig1.connect(sig2)`. `vc_list_interfaces` shows the interfaces and signals of a component.

## Building and testing a conveyor line

1. `vc_catalog_search` with `query: "feeder"` or `"conveyor"`, `manufacturer: "Visual Components"`.
2. `vc_add_component` for the feeder and the conveyors.
3. `vc_connect` with the feeder as component_a, then conveyor to conveyor.
4. `vc_simulation_run` with `duration_s: 60, reset: true`; the statistics (PartsEntered/PartsExited) show whether parts are flowing.
5. `vc_screenshot` with `fill: true` to check the result.

Conveyor look (Presets): `Presets` is a step property whose values are, among others, `Belt Conveyor` and `Roll Conveyor`
(not "Roller Conveyor"); `vc_props` refuses other values and lists the valid ones. After further property changes `Presets`
can read back as "Belt Conveyor" while the look stays as set: the look comes from `ShowBelts` / `ShowRollers`, so set
those for a roller conveyor (`ShowBelts=false`, `ShowRollers=true`) and check the look in a screenshot, not Presets.
Cycle time and throughput: `vc_throughput` (time between products per component, parts per hour, warm-up ignored with
`after_s`). `warmup_s` of `vc_simulation_run` only shifts VC's percentages; its part counters count from 0, so the
result adds `after_warmup` with the counts after the warm-up.

## Robots

Tools: `vc_robot_info`, `vc_robot_set_joints`, `vc_robot_move_to` (inverse kinematics, reports reachability),
`vc_robot_teach` (statement at the current pose), `vc_robot_edit_program`.

```python
import vcExecutor as vx
r = world.findComponent("R1")
ctrl = r.findBehavior("Controller")      # vcRobotController
ex = r.findBehavior("Executor")          # vcRobotExecutor
ctrl.Joints[0].CurrentValue = 30.0       # set the joint immediately
main = ex.Program.MainRoutine
s = main.createStatement(vx.vcStatementType.JOINT_MOTION)    # LINEAR_MOTION for linear
s.readIn()                               # REQUIRED: takes over the current pose; without it all joints stay 0
s.JointSpeed = 0.5
o = main.createStatement(vx.vcStatementType.ROBOTICS_DIGITAL_OUT); o.OutputPort = 1; o.OutputValue = True   # set_output
c = main.createStatement(vx.vcStatementType.ROBOTICS_CALL_ROUTINE); c.CallRoutine = ex.Program.findRoutine("Pick") or ex.Program.createRoutine("Pick")   # call
d = main.createStatement(vx.vcStatementType.ROBOTICS_DELAY); d.Delay = 1.5
sub = ex.Program.createRoutine("Pick")
```

Typical workflow for a program: `vc_robot_move_to` (move to the target, checks reachability), `vc_robot_teach`, repeat;
then `vc_simulation_run` and check for collisions with `detect_collisions: true`.

## Plausibility principles (every layout, every domain)

These hold everywhere, also where no recipe exists (AGVs, workstations, palletizing, modeled components).
`vc_layout_check` tests them; call it after building or changing a layout and before the first run. It is a self-check:
by default it checks only what was added, moved, connected or changed through MCP tools since the layout was created or
loaded (scope=all checks everything). Name components changed only with vc_run_python in `components`.
1. Nothing sits inside something else, except parts plugged together on purpose (vc_connect).
2. Everything stands upright (rx = ry = 0) on the floor or on something that carries it; nothing floats or sinks
   into the floor. Only a deliberate ceiling or wall mount may hang.
3. What carries something is clearly larger than the foot of what it carries: pedestal, table, stand, AGV deck,
   pallet at least 20 % larger (robot_stand sizes its pedestal to 1.3 x the robot base).
4. Sizes fit each other and the task: tool to part, conveyor width to part, robot reach to the work area, AGV to load.
5. Parameters of generic models stay in a sensible range; change positions rather than distorting proportions.
6. Keep clearance between components that are not connected: paths for people and vehicles, room for moving parts.
6b. Robots and workers stand on the loading side of the stations they serve (in front of a machine door, not behind it):
   the station's TransportIn ResourcePositionFrame says where; robot_stand station=... uses it.
7. Way of working: arrange logically, check plausibility and reach, run without collision detection, collision check last.
Look at the result: `vc_camera focus=[...]` from two directions and `vc_screenshot`; judge it as a planner would.

## Process Modeling: conveyor cell with robot pick and place (tested, read this first)

Feeder -> infeed conveyor -> pick station at the conveyor end -> robot -> place station (sink, or onto an outfeed conveyor).

Way of working (fastest, in tests one vc_batch call and no failed attempt):
1. Look in the Visual Components library FIRST (vc_catalog_search lists it first) and prefer its generic and parametric models;
   use another manufacturer's model only when it is asked for. Generic Articulated Robot: set `Reach` (DefineRobotSize=ByReach,
   default 1800 mm); Generic Cobot: link lengths L23Z / L34Z (600 / 500 = about 1300 mm reach); Parametric Suction Cup Gripper:
   SuctionCups_X/Y and SuctionCupDistance_X/Y.
   Choose components by SIZE. If the robot or gripper is not prescribed, pick one that fits: robot reach about 1.5-2 times the
   distance to its farthest target and enough payload for part + gripper; a gripper that covers the part (for a 604 x 400 mm
   box a suction plate of about 450 x 300 mm, e.g. Parametric Suction Cup Gripper with SuctionCups_X=6, SuctionCups_Y=4,
   distances 80 mm - NOT a 50 mm single cup). `vc_get_component` returns `size_mm` of every component.
   Do NOT shrink the Generic Articulated Robot far below its default: its joint bodies keep their size while the arms get
   shorter, below about 1400 mm Reach it looks folded and collides with itself. Keep Reach 1400-1800 (or more) and rather
   move the robot farther away from its stations (about 50-65 % of the reach). For a really small robot use the Generic Cobot.
   Standard pose before the run (robot_stand sets it): J1=0, J2=0, J3=90, J4=0, J5=90 (tool pointing down), J6=0.
2. Arrange logically with clearance (rules below), build everything in one `vc_batch`.
3. `vc_layout_check part_size_mm=[604,400,200]` and fix what it reports. `vc_check_reach` robot + stations: are grasp and approach points reachable from above? Fix before running.
4. Run WITHOUT collision detection (fast). Fewer parts than expected: `vc_flow_diagnose`, messages of the run.
5. Only at the end, once it runs: one `vc_simulation_run` with `detect_collisions=true` as acceptance check, and a screenshot.

Reference layout (UR10e, boxes 604 x 400 x 200, conveyors 700 mm high), all positions in mm:
- Feeder at 0,0; infeed conveyor 3000 long along +X (`ConveyorLength`), From Conveyor Process plugged to its end (x = 3200).
- Robot on its stand IN LINE with the infeed, 650 mm behind the pick station: x = 3850, y = 0, rz = 180, stand height 600.
- To Conveyor Process 650 mm beside the robot at x = 3850, y = 650, rz = 90; outfeed conveyor plugged to it, leaving along +Y.
- Stand (diameter 600) at least 300 mm clear of both conveyors. Result: 13 boxes in 120 s, no collision.

Steps (paths below `Models\Components\Visual Components\` of the eCatalog):
1. `Feeders\Feeder.vcmx` (the classic Feeder, NOT "Feeder Process") and `Conveyors\Conveyor.vcmx`; `vc_connect Feeder -> Conveyor`.
   Products from a catalog part: `vc_create_product_type name=CardboardBox component_uri=...\Packaging\Shipping Box.vcmx`, then
   `vc_product_creator_mode component=Feeder mode=single product_type=CardboardBox interval=8`.
2. `Flow Components\From Conveyor Process.vcmx`; `vc_connect Conveyor -> PickStation` plugs it to the conveyor END (OutInterface ->
   InInterface, not the SensorInterface). Its TransportIn takes the part "From Container".
3. Robot, gripper (`vc_connect Robot -> Gripper`), `Transport Controllers\Pick And Place Transport Controller.vcmx` ("PnP"), then
   `vc_pm_resources action=robot_stand controller=PnP robot=Robot x=... y=... rz=... pedestal_height=600`.
   IMPORTANT: the catalog PnP is a ceiling frame tilted rx=180 with a fixed configuration and a home pose for a hanging robot.
   A robot plugged into it and moved to the floor stands UPSIDE DOWN and stops with "Target unreachable". robot_stand makes it
   an upright round floor stand and puts the robot on top. When moving robots with vc_set_transform always give rx=0, ry=0.
4. Place station: `Flow Components\Sink Process.vcmx`, or `Flow Components\To Conveyor Process.vcmx` with
   `vc_connect PlaceStation -> Outfeed` (its OutInterface to the conveyor's InInterface).
5. `vc_process_overview`; flow steps in the flow group of the feeder's product type:
   `vc_process_flow flow_group=... steps=["FromConveyor","ToConveyor"]` (or "Sink").
6. `vc_transport_link action=create from=PickStation to=PlaceStation controller=PnP` (goes into that flow group automatically);
   `vc_process_cleanup apply=true` removes the feeder's unused default product type (VC_Cylinder).
7. `vc_check_reach component=Robot targets=["PickStation","PlaceStation"] part_height_mm=200`, then `vc_simulation_run`.

Pitfalls:
- TransportIn Source "From Previous Process" needs a transport link from the previous flow step in the same flow group;
  "From Container" needs a physical connection (conveyor plugged to the process).
- Flow steps in a flow group whose product type no feeder creates do nothing.
- The PnP approaches about 100 mm above the part top with the tool pointing down: targets are high (here 1000 mm).
- Change the layout only while the simulation is reset; the server resets automatically before a layout change and says so.

Diagnosis order: 1. `vc_flow_diagnose` (configuration issues with fix hints, ceiling frame / upside-down robot, what each process
waits for); 2. `new_messages` of `vc_simulation_run` (e.g. "out of reach", "Target unreachable"); 3. `vc_check_reach`;
4. `vc_screenshot` with `vc_camera fill=true elevation=35`.
## Process Modeling: cells per domain (tested, regression group "domains")

Same pattern everywhere: stations with processes, a transport controller, flow steps, transport links with that
controller, `vc_layout_check`, run, `vc_flow_diagnose`. Paths below `Models\Components\Visual Components\`.
- Machines with a built-in process: `Machines\Process Machine - CNC Mill.vcmx` (process "Generic Small Mill"),
  `Process Machine - CNC Lathe.vcmx` ("Generic Small Lathe"), `Process Machine - Work Table.vcmx`, `Manual Workstations\
  Manual Workstation.vcmx` ("ManualProcess"). Process names differ from component names: read them with
  `vc_process_overview` before `vc_process_flow`. Machining time: property `ProcessTime` (a distribution property:
  `vc_set_property value=30` for a constant, `value="normal(30, 3)"` for a distribution).
- AGV: `Transport Controllers\Mobile Robot Transport Controller.vcmx`, then `vc_pm_resources action=add controller=Fleet
  resource=...\Mobile Robots\Mobile Robot Resource.vcmx`; parking: `Navigation\Idle Location.vcmx`. Feeder at 0,0, mill at
  6000,0, sink at 6000,5000: 2 parts in 300 s with one AGV and 30 s machining.
- Worker: `Transport Controllers\Human Transport Controller.vcmx` + `vc_pm_resources action=add resource=human`; feeder ->
  manual workstation 4 m away -> sink: 7 parts in 300 s.
- Machine tending: the robot stands IN FRONT of the machine (its door, the loading side). Every station tells where its
  resource stands: the ResourcePositionFrame of its TransportIn (CNC lathe: 'ResourceLocation' on the -Y side).
  `robot_stand station=Lathe` places the robot there, square to the machine front, in line with the product position
  (chuck), about 0.55 x reach away, in the RETRACTED home pose (J2=-40, J3=130) with AutoHoming on: after loading, the
  arm returns out of the machine before the door closes (with AutoHoming off it stayed inside the lathe);
  vc_layout_check warns "stands behind/beside" otherwise. Lathe at 0,0, robot with `Robot Tools\Gripper 2-Finger.vcmx` via
  `robot_stand station=Lathe pedestal_height=500`, feeder at -900,-1700 and sink at 1100,-1700, both rz=180 so that their
  loading side faces the robot: 12 parts in 300 s.
- Palletizing (VC's own pattern): pallet line = classic Feeder -> Conveyor -> `Flow Components\Inline Process.vcmx` plugged
  to its end. Stacking upwards, the pallet line is LOW, near the floor: ConveyorHeight 300 and ConveyorWidth 1000 on feeder,
  conveyor and Inline Process, ShowBelts false / ShowRollers true (roller conveyor). Then the full stack (surface 444, top
  1044 for two 300 mm layers) ends about at the height of the infeed (700 + box), not far above it; `vc_palletize component=Stack part_size_mm=[300,400,300] pattern=[3,2,2] gap_mm=0
  pallet_size_mm=[1200,800]` (TransportIn pallet 'From Container', TransportPatternIn, AttachProduct, TransportOut). Product
  types Box (`Products and Containers\Box.vcmx`, 300x400x300) and Pallet (`Euro Pallet.vcmx`, 1200x800x144), each with its
  own feeder and flow group: Box ["FromConveyor","Inline Process"], Pallet ["Inline Process","Sink"]. Links: Pick -> Stack
  with the robot controller (flow_group Box), Stack -> Sink interpolating (flow_group Pallet). Lines 2.2 m apart, generic robot
  Reach 2200 between them at 2400,-1100 with a 3x4 suction gripper: 4-5 pallets of 12 boxes in 300 s.
- Humans and mobile robots start at their stations; vc_layout_check does not report them.

## Process Modeling: building a flow (process components only)

Tested workflow with the tools (feeder -> station -> sink, products flow):

1. `vc_catalog_search` with `query: "process"`, `manufacturer: "Visual Components"`; load: `Feeder Process`, `Process Node`, `Sink Process`
   (category Flow Components). Each one comes with a process and a transport node.
2. `vc_process_overview`: shows process names (e.g. "Feeder", "Process #1", "Sink"), product types and flow groups.
   The Feeder Process creates the product type and the flow group itself.
3. `vc_process_flow` with `steps: ["Feeder", "Process #1", "Sink"]`: order of the processes for the flow group.
4. `vc_transport_link` with `action: "create"`, `from`, `to` for each pair of consecutive components.
   Without a link the product stays where it is. `controller: "interpolating"` moves it directly (time via `transport_time`).
5. `vc_process_edit` with `action: "add"`, e.g. `statement: "delay"`, `index: 1`, `properties: {"Expression": "5"}` between
   TransportIn and TransportOut: processing time 5 s.
6. `vc_product_creator`: interval and product type of the feeder.
7. `vc_simulation_run` with `duration_s: 120, reset: true`; the statistics show PartsEntered/PartsExited per component.

A process usually starts with TransportIn (accept the product) and ends with TransportOut (pass it on) or Remove (sink).

In Python:

```python
pc = world.ProcessController
g = pc.FlowGroupManager.findGroup("Box") or pc.FlowGroupManager.createGroup("Box")
pt = pc.ProductTypeManager.createProductTypeTo(g, "Box")
seq = pc.FlowTable.getSequence(g) or pc.FlowTable.createSequence(g)
st = seq.createStep(); st.insertGroup(pc.ProcessManager.findProcessGroup("Process #1"))
ts = pc.TransportSystem
nodes = {n.Component.Name: n for n in ts.Nodes}
ts.createTransportLink(nodes["Feeder"], nodes["Station"], ts.Controllers[0], g)   # Controllers[0] = interpolating
ex = comp.findBehavior("ProcessExecutor"); p = ex.Processes[0]
s = p.createStatement(vx.vcStatementType.PROCESS_DELAY, 1); s.Properties["Expression"].Value = "5"
```

## Expressions in statements

Times, conditions and messages are expressions and are set as text (tested examples):

- Delay: `{"Expression": "5"}` (process) or `{"Delay": 1.5}` (robot)
- Condition: `{"Condition": "1 > 0"}`, robot input: `{"Condition": "IN[1]"}`
- Message: `{"Message": "\"done\""}` (text in quotation marks, otherwise it is read as a variable)

## Robot cell: gripper, signals, program

1. Load a gripper (`vc_catalog_search` `query: "gripper"`), mount it with `vc_connect`: `component_a` = robot, `component_b` = gripper.
   The gripper then sits on the flange and moves with the robot.
2. `vc_list_interfaces` on the gripper shows its signals (for the "Gripper 2-Finger": `IN_J1_Close`, `IN_J1_Open`, `OUT_J1_ClosedState`).
3. `vc_robot_connect_io`: e.g. `direction: "output", port: 10, signal_component: "G1", signal: "IN_J1_Close"`.
4. Program: `vc_robot_move_to` + `vc_robot_teach` for the points, and in between
   `vc_robot_edit_program` `action: "add", statement: "set_output", properties: {"OutputPort": 10, "OutputValue": true}`.
5. `vc_simulation_run`; afterwards `OUT_J1_ClosedState` was true in the test.

Set the tool frame: `vc_robot_frames` `kind: "tool", frame: 0, z: 150`; specify `tool: 0` when teaching.

## Robot cell and palletizing: rules for the acceptance run

Fixed rules; a run that skips one of them is not an acceptance.
1. Acceptance run = `vc_simulation_run detect_collisions=true`. It switches VC's joint limit value test on for the run
   (VC has it off by default) and returns exceeded joint limits as `errors`; `acceptance_passed` is true only without
   collisions and joint limit errors. A run without joint limit tests says nothing about the kinematics: a robot can fold
   through itself and still report "no collision". Outside the acceptance run: `vc_simulation_settings joint_limit_tests=["value"]`.
   VC keeps the joint limit tests only while an action (message, highlight or stop) is set; without one they read back as
   none. Both the tool and the acceptance run set "message" in that case.
2. Transfers between stations on different sides of the robot are PTP moves (rotation about J1) at an approach height above
   the highest obstacle. The Pick And Place Transport Controller drives the whole transfer with `LinkDefaults::ApproachMotion`:
   with LIN the straight line between pick and place can pass through the robot's base. `vc_pm_resources action=robot_stand`
   and `vc_transport_link` set PTP and at least 300 mm by default (`approach_motion`, `approach_mm`) and warn about LIN
   with more than 90 deg between the stations.
3. Before the run: `vc_check_reach` checks targets, approach points and the transfer between them with the controller's
   motion type (coupled joint limits of palletizers such as `max(J2-65,-20)` are evaluated). `vc_layout_check` warns about
   linear transfers (rule `transfer_motion`).
4. After the acceptance run, look at the motion: `vc_robot_motion_log` (min/max per axis, limit violations, LIN/PTP per
   segment, closest distance to the J1 axis) and a screenshot series or video of one cycle (`vc_export_animation`,
   `vc_screenshot` at several times). Figures alone are not enough.
5. After every change of port or interface properties (Ports, port spacing of wrappers, turntables, transfer units)
   check the connections again: `vc_props` reports `lost_connections`, `vc_list_interfaces` shows them.
6. Product balance per component: in = out + current. `vc_flow_diagnose` reports it after a run (`product_balance`); a
   difference means products vanished (e.g. a conveyor end without a successor deletes them silently).
7. Palletizers (4 axes): `robot_stand` switches AutoHoming off (a J1 swing after every part) and fills
   `Track::RobotJointsOnMove` with one value per joint.
8. `vc_check_reach` with the palletizing station as a target checks every place position of its pattern and warns when
   the carried part passes too low over the parts of the same layer or starts below the full stack's top. A target
   behind the robot is outside J1's range: turn the robot as `j1.suggestion` says instead of moving it closer.
   J1's zero direction and sense are measured on the model (`j1_convention`); `frame_source` names the frame the pattern
   starts from, `pattern_frame` sets another one.
9. Fences: `vc_layout_check` reports a fence inside the robot's reach (info: needs a safe zone in the robot controller)
   and conveyors that run through a fence without an opening.
10. Labels outward: `vc_palletize orient=label_outward label_side=+x` turns the outer parts so the label faces out
    (one TransportIn per position instead of VC's pattern, `variant` in the result); `rotations` sets the angle per
    position. After a run `vc_palletize verify=true` checks the result: parts per pallet = positions, every part within
    1 mm / 1 deg of its position, no part stuck on the station (`accepted`). Check before the pallet reaches a sink that
    deletes it. If the per-position variant does not pass, use the plain pattern.
11. Order of work. First the values that decide the targets: approach heights (`LinkDefaults::PickApproach` /
    `PlaceApproach`), stack height (layers x part height), conveyor heights. Then place the robot, then check. Before the
    first run, always: `vc_layout_check` -> `vc_check_reach` -> `vc_flow_diagnose` (configuration without a run) ->
    `vc_simulation_run` without collision detection; the acceptance run with `detect_collisions=true` comes last.
12. Stand height. `robot_stand stations=[pick, place] part_height_mm=...` without `pedestal_height` searches the stand
    height with VC's IK: the height at which the robot reaches the grasp and approach points of every station, and the
    lowest and highest layer of a pallet pattern, with the largest joint margin (`pedestal_height_from_stations` gives
    the working range). Unreachable targets in `vc_check_reach` come with `correction`: the smallest tested change of the
    base (`raise_mm`, `move_toward_targets_mm` along `direction_xy`, `new_base_world`). Check again afterwards.
13. High pallet line (pallet conveyor or pallet top clearly above the floor, e.g. 750 mm and more). Rule of thumb for the
    first estimate: flange height at the highest place point = top of the full stack + approach height + gripper
    height; the robot must reach that point and the lowest grasp point (first layer, or the infeed) with the same
    base height. A standard stand height (600 mm) is then usually too low: let `robot_stand stations=...` derive it,
    and keep the approach above the full stack's top (rule 8).
14. Stretch wrapper / turntable with infeed and outfeed in line (Stretch Wrapper Conveyor, VC 5.1; verified): set
    `Ports=2` AND `EqualPortSpazing=true` BEFORE connecting. `Ports=2` alone keeps the 90 deg spacing
    (`CustomPortSpazing`): the second port is then at the side, not opposite. With both: ioPort0 = infeed at
    -TurnTableDiagonal/2 on the component's x axis, ioPort1 = outfeed at +TurnTableDiagonal/2; the origin is the
    turntable centre, height `ConveyorHeight`. `TurnTableDiagonal` must be at least the diagonal of the pallet with its
    load (e.g. a 1200 x 800 pallet: diagonal about 1440 mm, so 1600..1700 mm). Each port has the sections flowIn
    (frame X axis inward) and flowOut (outward); `vc_connect` picks the section that puts the conveyor away from the
    wrapper and reports a conveyor that overlaps a neighbour as error. Connect: infeed conveyor = component_a with
    interface_a=OutInterface, wrapper = component_b with interface_b=ioPort0; then wrapper = component_a with
    interface_a=ioPort1, outfeed = component_b. After changing ports, check connections again (rule 5).
15. A process docked at a conveyor end takes the parts physically: its TransportIn Source must be "From Container".
    `vc_connect` sets it when the process has one process; with several it warns. `vc_flow_diagnose` reports a process
    at a conveyor end that waits for "From Previous Process".

## Pick and place with signal actions (tested)

Robots from the eCatalog come with signal actions: by default output 1-16 with value true grasps, with false releases
(part inside the detection volume of the tool frame), 17-32 and 49-80 draw traces, 33-48 mount/unmount tools, 81 records a swept volume.

1. `vc_robot_signal_actions` `component: "R1"` lists the configuration; `action: "set", type: "grasp", port: 1, tool: "1",
   detection_volume: [80, 80, 120]` adjusts it. The result warns if another action reacts to the same port and value.
2. Program: move above the part, `set_output` port 1 = true (grasp), move to the target, `set_output` port 1 = false (release).
3. `vc_simulation_run`: in the test the part hung on the robot (parent node "mountplate") after the grasp; a reset puts it back.

## Collision-free paths with the via solver (tested)

1. `vc_collision_detector` `action: "create", a: ["R1"], b: ["Obstacle"]` (the solver needs an active detector).
2. Make sure start and goal poses are valid: a pose with A5 = 0 is a wrist singularity and the solver refuses it.
3. `vc_path_check` `component: "R1"` shows which motion collides (time, joint values, parts).
4. `vc_via_solver` `component: "R1", index: 1, clearance_mm: 20` (the goal statement; the path is planned from the motion before it).
   The own planner inserts joint motions "Via1", "Via2" ... and verifies them with VC's interpolator (`verified_collision_free`).
   Tested: wall between start and goal, 2 via points in 1.9 s; `vc_simulation_run` with `detect_collisions` found no collision.
   A linear goal keeps its straight approach; the planner finds a free approach pose first (slower, several seconds).
   If no path is found: raise `max_time_s`, lower `clearance_mm`, or try another `seed`. `mode: "vc"` uses VC's own via solver.
   - After a reset the robot starts from the pose of the last run start; a collision reported at t = 0 can come from that move to the
     first statement, not from the solved path (set the robot to the first pose with `vc_robot_set_joints` before the run).

Caution: `vc_simulation_run` with `reset: true` restores the layout state saved at the start of the previous run.
Move components only after `vc_simulation` `action: "reset"`, otherwise the next run moves them back.

## 2D drawings (tested)

`vc_drawing`: `action: "template", template: "A3"`, then `action: "view", direction: "top", scale: "1:20"` (and further views with
`x`, `y` on the sheet), `action: "bom"` (balloons and parts table), `action: "export", path: "C:/.../layout.dwg"` (or .dxf, no dialog).
`action: "context", context: "configure"` returns to the 3D layout.

Dimensions: VC does not measure views. Create dimensions in the 3D layout first (`vc_annotations` `action: "dimension",
from_component, to_component`); VC copies them onto each new view (tested: `D_Box` appeared as `D_Box_drawing` in the front view).
A dimension perpendicular to the view plane is left out. `action: "dimensions"` adds dimensions made after the view.

## Component logic (tested)

`vc_component_script` `action: "set"` with a Python 3 script. OnRun must be a coroutine:

```python
import vcCore as vc
async def OnRun():
    await vc.delay(0.5)
    print("hello at", vc.getSimulation().SimTime)
```

A plain `def OnRun()` fails with "Function OnRun ... is not async." Output appears in the result of `vc_simulation_run` (new_messages).

Changing a long script: `vc_component_script action="replace"` (all edits apply or none, syntax-checked). Do not
rewrite the script text through vc_run_python.
- small change: `old`/`new` (old must be unique; `replace_all` for every occurrence);
- whole block: put marker comments into the script (`# BEGIN nose` ... `# END nose`) and replace with
  `begin="# BEGIN nose", end="# END nose", new="..."` (the markers stay);
- by line numbers: `action=get numbered=true` (or `from_line`/`to_line`), then `from_line=40, to_line=58, new="..."`
  (`to_line = from_line - 1` inserts). Several kinds in one call: `edits=[{...}, {...}]`.

Debugging a running script (tested): pause the run (`vc_simulation_run until_s=...`), then
`vc_script_eval component=Line_Control expr="len(queue)"` (any expression with the script's globals; without expr it lists
the variables). Over time: `vc_simulation_run watch=["Line_Control: len(queue)", "Sealer: state"]` logs every change with
its simulation time; no debug prints needed.

Known noise in the Output panel (robot controller SOAP start-up, 'Invalid URI: The hostname could not be parsed') is left out of
`new_messages` and `vc_get_messages` and only counted; `hide_messages=[regex]` hides more, `include_noise=true` shows
everything. The list is `message_noise` in known_pitfalls.json; add own patterns in %APPDATA%\VcMcp\known_pitfalls.json.

Collision events in Python (tested): `detector.OnCollision` is a `vcEvent`; assigning a function fails. Register with
`detector.OnCollision += handler` where `def handler(detector, records)` takes exactly two parameters. It fires only
while VC's collision detection is switched on (Simulation, Detect Collisions); `vc_simulation_run detect_collisions=true`
switches it on for the run. Usually `vc_simulation_run detect_collisions=true` with `collision_ignore` for wanted
contacts (hand on the door handle, part in the gripper) is enough; no checking script is needed.

Close-ups: `vc_camera focus=["Worker/RightHand"]` (node or feature of a component) or `target=[x,y,z]` plus
`distance`, `pan`, `elevation`. No helper components.

## Motion Controller programs (tested with "ACOPOS 6D S3 Shutle", B&R)

`vc_motion_program` `action: "teach", motion: "joint", drivers: [300, 0, 0, 0]` adds a motion to the given driver values,
`action: "add", statement: "delay", properties: {"Delay": "0.5"}`, `action: "save", path: "...vcprg"` (VC only loads .vcprg),
`vc_motion_program_transfer` loads a file or copies a program from another component. In the test the shuttle drove the joint motion;
a linear motion needs the planar track under the mover.

## Camera animation and video (tested)

1. Position the camera (`vc_camera` `view: "top"`), `vc_views` `action: "save", name: "Top"`; repeat for further views.
2. `vc_views` `action: "animate", steps: [{"view": "Top", "delay_s": 1}, {"view": "Front", "delay_s": 1.5}]`.
3. `vc_simulation_run` with `record_video: "C:/.../tour.avi"`: the camera follows the views. VC records AVI in real time;
   `.mp4` is converted with ffmpeg when it is installed (PATH or VCMCP_FFMPEG). `video_width`/`video_height`/`video_fps`
   set the format. Videos longer than about 100 s: add `background=true` and check with `vc_simulation_status`.
4. Test runs without the camera moving: `vc_simulation_run camera_animation=false` (or `vc_views action=animation_off`).

Fitting the camera (`vc_camera fill=true`, `vc_screenshot fill=true`) counts only visible geometry: hidden components,
nodes and features and things parked below the floor are left out, annotations never count. Hide parts instead of parking
them under the floor.

Emptying a layout but keeping views, camera animator and annotations: `vc_delete_component all=true` (one undo step;
`keep=[...]` for components that stay).

## Groups and other selection-based commands (tested)

`vc_selection` `action: "set", components: ["C1", "C2"]`, then `vc_execute_command` `id: "CreateGroup"` (`UnGroup` to undo).
The same pattern works for other commands that act on the selection.

## Connectivity without XML (partly tested)

`vc_connectivity` `action: "plugins"` shows the connection settings, `action: "add_server", plugin: "OPC UA",
settings: {"ServerUrl": "opc.tcp://host:4840"}` creates and connects the server (unnamed servers are addressed as "#1"),
`action: "browse_simulation", component: "C1"` lists variables such as "C1::ConveyorSpeed", `action: "add_group",
direction: "server_to_simulation"`, then `action: "add_pair", variable: "C1::ConveyorSpeed", server_item: "Objects/Line/Speed"`.
Pairing and browsing the server were not tested (no OPC UA server available).

## Physics (tested)

`vc_physics` `action: "add", component: "Box1", type: "entity"` gives a component a rigid body (VC's own Modeling > Physics command);
`action: "set", behavior: "Body", properties: {"Mass": 5}` changes it (the density follows). In the test a 200 mm box placed 1 m
above the floor fell to z = 0 within 0.9 s of simulation. Types: entity, joint (D6 joint, connect parent/child with set), cable,
path, container. `action: "remove"` deletes a behaviour.

Physics knowledge (verified in VC 5.2):
- Physics types: IN_PHYSICS (dynamic), KINEMATIC (moved by a script, pushes dynamic bodies), IN_CONTAINER, OUT_OF_PHYSICS.
- Collider per feature (`vcFeature.Collider`: BOX, BOXES, CAPSULE, DEFAULT, PRECISE, SPHERE, TRIMESH, NONE). A collider on a
  parent feature overrides its children - do not set one on the root. BOX under a linear/angular clone encloses ALL clones
  (one solid box): add own collider blocks directly under the root instead. TRIMESH only for static/kinematic bodies
  (PhysX warns "triangles are too big"); a composition of boxes is more stable. Invisible features still collide (helpers).
- Mass = collider volume x MaterialDensity (hull volume, not the real volume); calibrate with density *= target / Mass,
  repeat after collider changes (the mass updates late).
- Time step: the default 17 ms is too coarse for thin parts (5-8 mm); 4 ms works (`vc.getSimulation().PhysicsTimeStep`).
- Friction combines both partners: set both realistically; identical values make all parts move like one block - vary them
  a little per part. Sliding starts above tan(angle) > static friction.
- Heaps: restitution part-part 0, some damping (linear 0.1, angular 0.3), simplified colliders (3 boxes instead of 7): no
  permanent jitter and about 2x faster.
- Kinematic motion by script: set the pose every physics step, ramp amplitudes in and out with cosine ramps.
- Long physics runs: `vc_simulation_run background=true` and `vc_simulation_status`.

## Navigation (Beta, tested with VC's "AMR and Human collision avoidance layout (Beta)")

1. Load pathways, a Navigation Controller (Beta), transport controllers and resources (or VC's sample layout from the eCatalog).
2. `vc_navigation` `action: "generate"` builds the mesh (in the sample: 25 polygons); `action: "status"` lists the connected pathways
   and transport controllers.
3. `action: "obstacles", components: [...]` marks components as obstacles; build the mesh again afterwards.
4. Run the simulation; `action: "agents"` shows speed, target state and remaining path corners of each moving resource.
## Program analysis without simulation (tested)

- `vc_path_check` `component: "R1"` follows called routines and every If/While branch ('at' like `Main/1>PickSub/0`, `Main/3:If[0]/0`).
  It warns if a gripper attached to the robot is not in any collision detector; `vc_collision_detector` includes attached
  components by default (include_attached).
- `vc_via_solver` `component: "R1", all: true` solves every colliding motion of the program, including the first motion of a
  subroutine (planned from the caller's pose). `replace_vias: true` removes via points of an earlier planning first (e.g. after
  the gripper was added to the detector: the old via points collided with the gripper).
- `vc_cycle_time` `component: "R1"`: motion times from VC's interpolator plus delays, per routine and the largest contributors.
- `vc_robot_placement` `component: "R1", search_radius_mm: 300, step_mm: 150, rotations_deg: [0, 90]`: ranks positions by
  reachable targets, collisions and distance to the joint limits; apply with `vc_set_transform` (undoable).
- Undo works for vc_robot_teach, vc_robot_edit_program, vc_robot_program import/copy and vc_via_solver.

## Parameter study (tested)

`vc_parameter_study` `duration_s: 40, parameters: [{tool: "vc_product_creator_mode", arguments: {component: "F1", mode: "single"},
argument: "interval", values: [2, 5, 10]}], objective: {metric: "F1.PartsExited", goal: "max"}, restore: [{tool:
"vc_product_creator_mode", arguments: {component: "F1", mode: "single", interval: 5}}]` gave 20 / 8 / 4 parts. Plain
properties: `{component: "C1", property: "ConveyorSpeed", values: [100, 400]}` (restored automatically). The feeder interval
is not a property of the ProductCreator behaviour but of its feed mode, therefore the tool call.

## Assemblies, product filters, resources (tested)

- `vc_assembly` `action: "create_pattern", name: "TwoParts", slots: [{product_type: "PartA", position: [0,0,50]}, ...]`, then
  `create_type`, `set_root_pattern`, `add_step` (position relative to the parent step).
- `vc_product_filter` on a statement index: `{type: "product_type", product_types: ["PartA"]}`, `{type: "property",
  property: "Product.Weight", operator: ">", value: 2}`, `{type: "expression", expression: "..."}` or `{type: "combination",
  parts: [...]}`. VC creates product type filters only as CONFIGURABLE_PRODUCT_TYPE (PRODUCT_TYPE is refused); the tool does that.
- `vc_pm_resources` `action: "create_controller", model: "human_controller"`, then `action: "add", controller: ..., resource:
  "human", count: 2` loads and connects the humans to the controller's Resources interface.
## Things that crash Visual Components 5.1

- Reading `vcView.Flags` (Python 3) crashes the application. `vc_views` never reads it.
- Touching a motion interpolator (`ctrl.createMotionInterpolator()`) after its robot was deleted (e.g. new layout) breaks Python
  in VC with access violations until VC is restarted. Never keep interpolators beyond one script.
- Every interpolator VC creates is updated on each joint change and never freed: creating thousands makes moving the robot
  slow (0.02 ms -> 27 ms per joint change). Reuse one per robot within a script.

## Copying programs and exchanging robots (tested)

- `vc_robot_program` `action: "copy", from: "R1", to: "R2"` copies all routines, positions, If/While blocks, tool/base references
  and calls. `action: "export", path: "...json"` and `action: "import"` store and load programs.
- `vc_robot_exchange` `robot_a`, `robot_b` swaps positions, programs and the plugged-on gripper; the gripper reconnects its signals itself.
  To replace a robot model: load the new robot, exchange, delete the old robot.
Reachability and distance: `vc_robot_move_to` reports `reached`; `vc_measure` and `vc_collision_detector` check distances and collisions.

## Attaching, cloning, sub-layouts

Tools `vc_attach`, `vc_clone`, `vc_sublayout`. In Python:

```python
keep = comp.WorldPositionMatrix
node.attachChild(comp)                 # CAUTION: takes over the old matrix as the relative position, the component jumps
inv = node.WorldPositionMatrix; inv.invert()
comp.PositionMatrix = inv * keep       # restore the world position
world.attachChild(comp)                # detach
c2 = comp.clone()                      # clone; position via c2.PositionMatrix
lay = world.createLayout("Cell A"); lay.attachChild(comp)   # sub-layout
```

## Parametric components and physics with the tools (tested, regression group "modeling")

- `vc_property action=create name=Laenge min=700 max=2000 step=100 default=1200`: step property, usable in expressions.
- `vc_feature action=create type=block dims={length, width, height} pose={...}` (origin = corner, `centered=true`), `set`
  checks expressions (Tx not TX), names are made unique; `vc_colliders` shows effective colliders and pitfalls.
- `vc_link name=Door type=rotational axis=Z offset="Tx(Laenge/2-20)" min=0 max=110 move_features=["Panel"]`: link with
  joint, limits (as text), servo controller for jogging; the pivot follows the size property.
- `vc_parametrize property=Laenge axis=x default=1200 fixed_half=100 band=50`: primitives are collapsed to meshes, long meshes
  cut at the zone borders (`vc_mesh` alone cuts at given planes), middle zone fixed, outer zones move +/- delta/2, band
  pieces stretch. Tested: 1200 -> 1500 -> 800 mm, symmetric. Once per axis (Breite on y). Save the layout before.
- `vc_geometry action=copy from_component/from_feature to_component/to_feature`: copies geometry sets in a clear direction.
- `vc_save_component my_models=true category=... description=...`: into the eCatalog's My Models.
- `vc_run_python transaction_components=["Cell"]`: on an error the component is restored (even if the code renamed it).
- Physics: `vc_scatter template=Part volume={min,max} count=650 rotation_ranges={rz:[0,360]} property_ranges=
  {"Body.Static Friction":[0.30,0.40]}`; `vc_physics_settings filter=Part_ set={"Restitution": 0}`;
  `vc_physics_stats action=snapshot`, run, `action=compare` (median/p90/max movement, at_rest), `action=volume|fill
  volume_component=Crate min=[..] max=[..]` (inside/outside, fill height grid); `vc_recorder action=start components=[...]
  interval_s=0.01`, run, `action=stop csv_path=...` (exact simulation times). Physics entity property names contain spaces
  ("Static Friction", "Linear Damping").

## Modeling a component with a joint and saving it

```python
import vcCore as vc, vcFeatures as vf, vcBehaviors as vb
comp = world.createComponent("Slider")
base = comp.RootFeature.create(vf.vcFeatureType.BLOCK, "Base")
link = comp.createLink("Carriage")                       # movable node
blk = link.RootFeature.create(vf.vcFeatureType.BLOCK, "CarriageBlock")
link.Offset.Value = "Tz(100)"                            # position of the node as an expression (a matrix does NOT work here)
link.JointType = vc.vcJointType.TRANSLATIONAL            # or ROTATIONAL
dof = link.Dof
dof.AxisType = vc.vcJointAxis.PLUS_X
dof.MinLimit.Value = "0"; dof.MaxLimit.Value = "800"
servo = comp.createBehavior(vb.vcBehaviorType.SERVO_CONTROLLER, "Servo")
dof.Controller = servo                                   # the joint appears as servo.Joints[0]
dof.VALUE = 400.0                                        # move the joint immediately
frame = comp.RootFeature.create(vf.vcFeatureType.FRAME, "PickFrame")
m = vc.vcMatrix.new(); m.translateAbs(500, 100, 100); frame.PositionMatrix = m
comp.rebuild()
```

Joint and servo pitfalls (tested):

- `dof.MaxSpeed`, `MaxAcceleration`, `MaxDeceleration`, `SoftMinLimit`, `SoftMaxLimit` and `SettleTime` only exist
  once `dof.Controller` is set. Before that, `dof.MaxSpeed = 500` raises "rVariable with name MaxSpeed not found".
  Assign the controller first; then `dof.MaxSpeed = 500.0` works directly.
- `servo.setMotionTime(t)` must come AFTER `servo.setJointTarget(...)`, because `setJointTarget` recalculates the
  motion time from the speed limits. Then `await servo.move()`; `servo.calcMotionTime()` shows the time that will be used:
  ```python
  servo.setJointTarget(0, 800.0); servo.setMotionTime(4.0); await servo.move()   # takes exactly 4.0 s
  servo.setMotionTime(4.0); servo.setJointTarget(0, 0.0); await servo.move()     # time ignored (2.6 s from MaxSpeed)
  ```
- Moving a feature into another node: `clone()` plus `attachChild()`, then `comp.rebuild()`. Directly after that,
  `Geometry.BoundingBox` is in the feature's own coordinates, not the node's. For a world box of a node or feature,
  use `vc_camera focus=["Comp/Feature"]` (it reports the box size) or the feature's `NodePositionMatrix`.
- A material with opacity 0 is drawn black (reported from a test); hide geometry with the feature's `Visible = False`
  instead (tested: hidden features are left out of camera framing problems and of the collision check).

Saving: tool `vc_save_component`. In Python, `comp.save()` requires a file URI
(`"file:///C:/Path/File.vcmx"`); a normal path fails without raising an exception.

## Animated export for Blender (vc_export_animation, tested)

- `vc_export_animation path=...glb duration_s=...` records the simulation from t=0 and writes an animated GLB (glTF):
  works in every VC edition. `vc_export` to .fbx needs the FBX add-on of another licence (it otherwise writes 0 bytes;
  the server now reports that).
- What is recorded per frame: world pose of every node with geometry, visibility (scale 0 = hidden, STEP), components
  created and removed during the run (feeders, process modeling; parts of one type share one mesh), optional geometry
  variants of a property (`led_property` or `variants`, e.g. a shape or LED property that rebuilds the geometry),
  optional VC camera (`record_camera`), lights from components with a property GLTF_LIGHT or BLENDER_OBJECT_TYPE
  (SUN_LIGHT, POINT_LIGHT, SPOT_LIGHT, AREA_LIGHT -> spot; Power in W; shines along the component's -Z).
- Not recorded: material changes during the run (e.g. a lamp that switches its node material); geometry of light
  components.
- Materials: colour and opacity from VC, metal words (alu, stahl, blech, steel, metal) -> metallic, glass -> smooth;
  `material_table` (CSV material;metallic;roughness;opacity;emissive) overrides; `write_material_table=true` writes a
  template with all used materials.
- Result: size, frames, objects, channels, triangles, check result, warnings; `<name>_Blender_Setup.py` sets the fps
  BEFORE the import and the frame range afterwards. `action=check` validates a GLB, `action=preview time_s=...` renders a
  simple picture to compare with `vc_screenshot` at the same time.
- The layout is unchanged afterwards (helper component GLTF_Recorder removed, start state saved again, not saved).

Reading poses in your own scripts during a run: VC updates joint values and world matrices only when it renders
(at speed 20 rarely). Call `vc.getSimulation().update()` right before reading (verified in VC 5.1). Servo values of a
running `srv.move` advance only at scheduler events, so read inside a script after `await vc.delay(...)`, not from
outside while paused at an arbitrary time; `vc_relpose at_time_s=...` does that for you.
In some sessions VC renders no frames at all during a fast run (SimulationRender is not raised, its collision events
are missing too). The server therefore samples motion logs, throughput and collision checks every few hundredths of a
second of SIMULATION time (ISimulation.ScheduleCallback) and calls update() first.

## Human poses (vc_human_pose, tested)

- VC's human models (Human (Otto/Anna), Mannequin) have one servo controller with joints named like their nodes:
  Pelvis (mm), Spine, Chest, Neck, Head, R/LThigh, R/LCalf, R/LFoot, R/LArm, R/LArmTwist, R/LElbow, R/LForeArm, R/LWrist
  (degrees). The hand geometry sits on the wrist nodes.
- Person coordinates: +X forward, -Y right side, Z up, origin on the floor. RArm 90 raises the right arm forward.
- `vc_human_pose pose={...} report=[right_hand, head]` gives boxes from the real mesh points (the component's bounding
  box is far too large for this). `path_check` interpolates between poses and checks edges ({x, z, toward}: beyond x the
  parts must stay above z) and boxes; the pose is restored unless keep_pose=true.
- Joint signs (tested): Thigh + = leg forward, Calf - = knee bent, Spine + = bend forward, Arm + = arm forward, Elbow + =
  elbow bent, Pelvis - = whole body lower (mm, the feet go down too).

## Human motion programs (vc_human, tested)

- For a worker WITHOUT Process Modeling (videos, glTF export): `vc_human steps=[...]` writes the component script
  McpHumanProgram; it runs when the simulation starts. Steps: walk {to, via, rz, speed}, turn {rz}, pose {pose, time_s},
  grasp {part, hand}, release {part, onto, at}, work {time_s}, wait {time_s}. `action=plan` gives the timeline only.
- Natural motion: the human's HumanExecutor holds VC's own animation routines (Default_Walk, Default_WalkWithPart,
  Default_Stand, Default_StandWithPart, Default_Pick, Default_Place, Default_Work ...: joint motion keyframes). Played as
  joint motions they look robotic (kinks at every keyframe, turning on the spot). vc_human reads these keyframes from the
  model, interpolates them with closed Catmull-Rom splines, eases poses in and out (smoothstep), fades the gait in and out
  with the walking speed, ties the gait phase to the distance walked and turns into curves while walking.
- grasp with hand=both: the part is held between the palms as in the carry pose (upright, its turn about Z kept); it hangs
  on the right wrist node. release with `at` puts the part's origin at [x, y, z]; `onto` attaches it to a component.
  VC's reset restores positions and attachments.
- A human without a transport controller prints "Not connected to transport controller" at the start (its own
  ResourceScript); harmless. A human driven by a transport controller must not get a program.
- Feet stay on the floor: for every pose the Pelvis value is corrected from the foot mesh points.

## Own geometry: meshes and textures

- `vc_feature action=create type=mesh sets=[{points, triangles, material}]` builds triangle geometry (one set per material)
  and does what VC needs to show it: `set.update()`, `setModified()` and a rebuild of the component.
- Seen in VC 5.2: after a later `comp.rebuild()` such geometry can turn invisible although the data is still there.
  `save_reload=true` saves the component as .vcmx and loads it again; the geometry then comes from the file and stays.
  The reloaded component is a new object: connections and an attachment are reported and must be made again.
- Textures: VC does not show a texture on triangle sets created in Python, even with UVs set. What works: a colour per
  material (one set per colour, e.g. a logo from coloured triangles), or a texture on a material of imported geometry
  (`vc_import_cad` with a file that carries UVs, then `vc_materials`).

## What does not work (yet)

- Connectivity: `vc_connectivity` only works if the add-on is enabled in VC.
- Modeling wizards (Conveyor, End Effector, Machine ...): interactive, no tool.

## Exploring the API

```python
import inspect
obj = world.findComponent("R1").findBehavior("Executor")
for n in dir(type(obj)):
    if not n.startswith('_'):
        print(n, '::', (inspect.getdoc(getattr(type(obj), n)) or '').split('\n')[0])
```

Or tool `vc_python_api` with `name: "vcRobotics.vcRobotExecutor"` or `search: "createStatement"`.
