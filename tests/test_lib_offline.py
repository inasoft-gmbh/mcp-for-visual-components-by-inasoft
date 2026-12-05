# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

"""Offline unit tests for the pure helpers of vcmcp_lib.py (no Visual Components needed): joint limit expressions,
coupled limit envelopes, geometry, allowed values of step properties, mesh input.

    python tests/test_lib_offline.py          (any Python 3; also with VC's own Python 3)
"""
import os
import sys
import types
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
LIB = os.path.join(HERE, "..", "src", "VcMcp.Plugin", "Python", "vcmcp_lib.py")


def _load_lib():
    # vcCore and vcBehaviors exist only inside VC; the helpers tested here do not use them
    for name in ("vcCore", "vcBehaviors"):
        if name not in sys.modules:
            m = types.ModuleType(name)
            m.__getattr__ = lambda attr: type(attr, (), {})
            sys.modules[name] = m
    ns = {"__name__": "vcmcp_lib"}
    with open(LIB, encoding="utf-8") as f:
        exec(compile(f.read(), LIB, "exec"), ns)
    return ns


L = _load_lib()


class Joint(object):
    def __init__(self, name, lo, hi):
        self.Name, self.MinValue, self.MaxValue = name, lo, hi


def palletizer():
    """A 4-axis palletizer with the coupled J3 limits of a parallelogram arm."""
    return [Joint("A1", -165, 165), Joint("A2", -40, 85),
            Joint("A3", "max(J2-65,-20)", "min(J2+65,120)"), Joint("A4", -300, 300)]


class LimitTests(unittest.TestCase):
    def test_number_and_text_number(self):
        self.assertEqual(L["_limit_value"](12, {}), 12.0)
        self.assertEqual(L["_limit_value"](" -40.5 ", {}), -40.5)

    def test_coupled_expression(self):
        env = L["_limit_env"](palletizer(), [0, 10, 0, 0])
        self.assertEqual(L["_limit_value"]("max(J2-65,-20)", env), -20.0)
        self.assertEqual(L["_limit_value"]("min(J2+65,120)", env), 75.0)

    def test_joint_name_in_expression(self):
        env = L["_limit_env"](palletizer(), [0, 80, 0, 0])
        self.assertEqual(L["_limit_value"]("A2-65", env), 15.0)

    def test_rejects_unsafe_or_unknown(self):
        env = L["_limit_env"](palletizer(), [0, 0, 0, 0])
        for bad in ("J2 > 0 ? 10 : 20", "__import__('os')", "open('x')", "J9+1", "J2; 1"):
            with self.assertRaises(ValueError, msg=bad):
                L["_limit_value"](bad, env)

    def test_joint_limits_at_pose_and_fallback(self):
        joints = palletizer() + [Joint("A5", "J2 > 0 ? 1 : 2", 10)]
        lo, hi = L["_joint_limits"](joints, [0, -30, 0, 0, 0])
        self.assertEqual(lo[2], -20.0)                 # max(-95, -20)
        self.assertEqual(hi[2], 35.0)                  # min(35, 120)
        self.assertEqual(lo[4], -360.0)                # cannot be evaluated: never blocks

    def test_violation_of_coupled_limit(self):
        # the case from the palletizing test: J2 = -87 is outside -40, and J3 = 0 outside min(J2+65,120) = -22
        v = L["_limit_violations"](palletizer(), [0, -87, 0, 0])
        self.assertEqual(sorted(x["joint"] for x in v), ["A2", "A3"])
        self.assertEqual(L["_limit_violations"](palletizer(), [0, 20, 30, 0]), [])

    def test_static_envelope(self):
        lo, hi = L["_static_limits"](palletizer())
        self.assertEqual((lo[1], hi[1]), (-40.0, 85.0))
        self.assertEqual(lo[2], -20.0)                 # max(J2-65,-20) over J2 in [-40, 85]: -20 .. 20
        self.assertEqual(hi[2], 120.0)                 # min(J2+65,120) over J2 in [-40, 85]: 25 .. 120

    def test_is_number(self):
        self.assertTrue(L["_is_number"]("12.5"))
        self.assertFalse(L["_is_number"]("max(J2-65,-20)"))


class GeometryTests(unittest.TestCase):
    def test_segment_distance(self):
        d = L["_seg_axis_distance"]
        self.assertAlmostEqual(d(-1000, 0, 1000, 0, 0, 0), 0.0)          # straight through the robot base
        self.assertAlmostEqual(d(-1000, 500, 1000, 500, 0, 0), 500.0)
        self.assertAlmostEqual(d(1000, 0, 2000, 0, 0, 0), 1000.0)         # beyond the segment end: the end point
        self.assertAlmostEqual(d(300, 400, 300, 400, 0, 0), 500.0)        # zero length


class AllowedValueTests(unittest.TestCase):
    def test_canonical_spelling(self):
        allowed = ["Belt Conveyor", "Roll Conveyor"]
        c = L["_canonical_allowed"]
        self.assertEqual(c("Roll Conveyor", allowed), "Roll Conveyor")
        self.assertEqual(c("roll conveyor", allowed), "Roll Conveyor")
        self.assertEqual(c("Roll-Conveyor", allowed), "Roll Conveyor")
        self.assertEqual(c("Roller Conveyor", allowed), "Roller Conveyor")   # not meant: stays, VC refuses it

    def test_message_lists_values_and_suggestion(self):
        class P(object):
            Name, Value = "Presets", "Belt Conveyor"
        msg = L["_not_allowed"](P(), "Roller Conveyor", ["Belt Conveyor", "Roll Conveyor"])
        self.assertIn("Roll Conveyor", msg)
        self.assertIn("Did you mean", msg)
        self.assertIn("VC kept 'Belt Conveyor'", msg)

    def test_allowed_values_from_either_attribute(self):
        class A(object):
            AllowedValues = ["a", "b"]

        class S(object):
            AllowedValues = None
            StepValues = [1, 2]
        self.assertEqual(L["_allowed_values"](A()), ["a", "b"])
        self.assertEqual(L["_allowed_values"](S()), [1, 2])
        self.assertEqual(L["_allowed_values"](object()), [])


class J1Tests(unittest.TestCase):
    def test_wrap(self):
        self.assertEqual(L["_wrap180"](190), -170)
        self.assertEqual(L["_wrap180"](-190), 170)
        self.assertEqual(L["_wrap180"](45), 45)

    def test_station_behind_the_robot(self):
        # robot at rz=90, pick at world 270 deg (behind), place at world 0 deg; J1 +-165
        sug = L["_j1_turn"]([("Pick", -90.0), ("Place", 0.0)], -165.0, 165.0, 90.0)
        self.assertIsNotNone(sug)
        after = sug["j1_after_deg"]
        self.assertTrue(all(-160 <= v <= 160 for v in after.values()), after)
        self.assertEqual(sug["j1_swing_deg"], 90.0)                  # the short way round

    def test_convention_counterclockwise_and_clockwise(self):
        # flange at 30 deg with J1 = 0, turned to 35 deg by J1 = +5: zero 30, counterclockwise
        self.assertEqual(L["_j1_convention"](30.0, 35.0, 0.0, 5.0), {"zero_deg": 30.0, "sense": 1})
        # KUKA-like: J1 = 10 puts the flange at -10 deg, J1 = 15 at -15 deg: zero 0, clockwise
        self.assertEqual(L["_j1_convention"](-10.0, -15.0, 10.0, 5.0), {"zero_deg": 0.0, "sense": -1})
        # across +-180 and with a negative step at the upper limit
        self.assertEqual(L["_j1_convention"](178.0, -177.0, 0.0, 5.0)["sense"], 1)
        self.assertEqual(L["_j1_convention"](40.0, 35.0, 160.0, -5.0), {"zero_deg": -120.0, "sense": 1})

    def test_convention_not_a_vertical_turn(self):
        self.assertIsNone(L["_j1_convention"](30.0, 30.2, 0.0, 5.0))      # flange did not turn about z
        self.assertIsNone(L["_j1_convention"](30.0, 50.0, 0.0, 5.0))      # turned far more than J1

    def test_j1_value_with_convention(self):
        v = L["_j1_value"]
        self.assertEqual(v(45.0, 0.0, 1), 45.0)
        self.assertEqual(v(45.0, 0.0, -1), -45.0)                      # clockwise J1: the same target needs -45
        self.assertEqual(v(-170.0, 90.0, 1), 100.0)                    # zero towards +y

    def test_turn_with_clockwise_j1(self):
        # J1 clockwise, range -30 .. 170: a station at world 90 deg needs J1 = -90 with rz 0, outside the range
        sug = L["_j1_turn"]([("Pick", 90.0)], -30.0, 170.0, 0.0, zero=0.0, sense=-1)
        self.assertIsNotNone(sug)
        self.assertTrue(-25 <= sug["j1_after_deg"]["Pick"] <= 165, sug)

    def test_no_orientation_fits(self):
        # three stations 120 deg apart cannot all be inside +-50
        self.assertIsNone(L["_j1_turn"]([("A", 0.0), ("B", 120.0), ("C", -120.0)], -50.0, 50.0, 0.0))


class PalletTests(unittest.TestCase):
    def test_outward_angles_3x2(self):
        o = L["_outward_angle"]
        self.assertEqual(o(0, 0, [3, 2, 1]), 180.0)                  # left column: -x
        self.assertEqual(o(2, 1, [3, 2, 1]), 0.0)                    # right column: +x
        self.assertEqual(o(1, 0, [3, 2, 1]), -90.0)                  # middle of the front row: -y
        self.assertEqual(o(1, 1, [3, 2, 1]), 90.0)

    def test_inner_position_has_no_outside(self):
        self.assertIsNone(L["_outward_angle"](1, 1, [3, 3, 1]))

    def test_rotations_label_outward_and_layers(self):
        r = L["_pallet_rotations"]({"orient": "label_outward", "label_side": "+y"}, [3, 2, 2], [300, 400, 300])
        self.assertEqual(len(r), 12)
        self.assertEqual(r[:6], r[6:])                               # same per layer
        self.assertEqual(r[0], 90.0)                                 # -x outward, label on +y: turn +90 ... wrapped
        self.assertIsNone(L["_pallet_rotations"]({}, [3, 2, 1], [1, 1, 1]))

    def test_rotations_list(self):
        self.assertEqual(L["_pallet_rotations"]({"rotations": [0, 90]}, [2, 1, 2], [1, 1, 1]), [0.0, 90.0, 0.0, 90.0])
        with self.assertRaises(ValueError):
            L["_pallet_rotations"]({"rotations": [0, 90, 180]}, [2, 1, 2], [1, 1, 1])
        with self.assertRaises(ValueError):
            L["_pallet_rotations"]({"orient": "sideways"}, [2, 1, 1], [1, 1, 1])


class PalletVerifyTests(unittest.TestCase):
    EXPECTED = [("PalPos_1", -150, -200, 144, 0, 0, 180), ("PalPos_2", 150, -200, 144, 0, 0, 0)]

    def test_parts_in_place(self):
        rows, wd, wa, outside, dup = L["_match_positions"](
            [("Box 1", -150.4, -200, 144, 0, 0, -179.6), ("Box 2", 150, -199.5, 144, 0, 0, 0.3)], self.EXPECTED, 1.0, 1.0)
        self.assertEqual([r["position"] for r in rows], ["PalPos_1", "PalPos_2"])
        self.assertEqual((outside, dup), ([], []))
        self.assertLess(wa, 1.0)                                       # 180 and -179.6 are 0.4 deg apart

    def test_turned_or_shifted_part_and_duplicate(self):
        rows, wd, wa, outside, dup = L["_match_positions"](
            [("Box 1", -150, -200, 144, 0, 0, 0), ("Box 2", -148, -200, 144, 0, 0, 180)], self.EXPECTED, 1.0, 1.0)
        self.assertEqual(len(outside), 2)                              # wrong way round, 2 mm off
        self.assertEqual(dup, ["PalPos_1"])

    def test_product_kind(self):
        class C(object):
            def __init__(self, n):
                self.Name = n
        self.assertEqual(L["_product_kind"](C("Box #12")), "Box")
        self.assertEqual(L["_product_kind"](C("Euro Pallet_3")), "Euro Pallet")


class MeshInputTests(unittest.TestCase):
    def test_single_set_from_top_level(self):
        sets = L["_mesh_sets"]({"points": [[0, 0, 0], [100, 0, 0], [0, 100, 0]], "triangles": [[0, 1, 2]], "material": "red"})
        self.assertEqual(len(sets), 1)
        self.assertEqual(sets[0]["points"][1], (100.0, 0.0, 0.0))
        self.assertEqual(sets[0]["material"], "red")

    def test_bad_index_and_too_few_points(self):
        with self.assertRaises(ValueError):
            L["_mesh_sets"]({"sets": [{"points": [[0, 0, 0], [1, 0, 0], [0, 1, 0]], "triangles": [[0, 1, 3]]}]})
        with self.assertRaises(ValueError):
            L["_mesh_sets"]({"sets": [{"points": [[0, 0, 0], [1, 0, 0]], "triangles": [[0, 1, 1]]}]})
        with self.assertRaises(ValueError):
            L["_mesh_sets"]({"sets": [{"points": [[0, 0], [1, 0, 0], [0, 1, 0]], "triangles": [[0, 1, 2]]}]})


if __name__ == "__main__":
    unittest.main()
