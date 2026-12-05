"""
Clean-room Lethal Company Player Armature Generator for Blender.

Generates templates/blender/lc-player-armature-cleanroom.blend containing ONLY
original procedural armature bones matching the verified Lethal Company v81
player bone names and parent hierarchy (third-person `metarig` and first-person
`ScavengerModelArmsOnly/metarig`). Zero game meshes, textures, or animations
are included.

Usage:
    blender --background --python templates/blender/build_cleanroom_armature.py
"""

import os
import bpy
from mathutils import Vector

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
OUT_BLEND = os.path.join(SCRIPT_DIR, "lc-player-armature-cleanroom.blend")


def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def add_bone(edit_bones, name, head, tail, parent=None, connect=False):
    bone = edit_bones.new(name)
    bone.head = Vector(head)
    bone.tail = Vector(tail)
    if parent is not None:
        bone.parent = parent
        bone.use_connect = connect
    return bone


def add_hand_fingers(edit_bones, hand_bone, side):
    sign = -1.0 if side == "L" else 1.0
    base = hand_bone.tail
    specs = [
        ("finger1", (0.045 * sign, -0.02, 0.03), (0.08 * sign, -0.02, 0.055), (0.11 * sign, -0.02, 0.075)),
        ("finger2", (0.032 * sign, -0.02, 0.075), (0.038 * sign, -0.02, 0.125), (0.042 * sign, -0.02, 0.17)),
        ("finger3", (0.008 * sign, -0.02, 0.08), (0.008 * sign, -0.02, 0.135), (0.008 * sign, -0.02, 0.185)),
        ("finger4", (-0.018 * sign, -0.02, 0.078), (-0.02 * sign, -0.02, 0.128), (-0.022 * sign, -0.02, 0.172)),
        ("finger5", (-0.042 * sign, -0.015, 0.072), (-0.046 * sign, -0.015, 0.112), (-0.05 * sign, -0.015, 0.148)),
    ]
    for prefix, p0, p1, p2 in specs:
        b0 = add_bone(
            edit_bones,
            f"{prefix}.{side}",
            base + Vector(p0),
            base + Vector(p1),
            parent=hand_bone,
            connect=False,
        )
        add_bone(
            edit_bones,
            f"{prefix}.{side}.001",
            base + Vector(p1),
            base + Vector(p2),
            parent=b0,
            connect=True,
        )


def add_arm_chain(edit_bones, spine003, side, z_offset=0.0):
    sign = -1.0 if side == "L" else 1.0
    sh = add_bone(
        edit_bones,
        f"shoulder.{side}",
        (0.06 * sign, 0.0, 1.48 + z_offset),
        (0.20 * sign, 0.0, 1.49 + z_offset),
        parent=spine003,
        connect=False,
    )
    upper = add_bone(
        edit_bones,
        f"arm.{side}_upper",
        sh.tail,
        (0.55 * sign, 0.0, 1.47 + z_offset),
        parent=sh,
        connect=False,
    )
    lower = add_bone(
        edit_bones,
        f"arm.{side}_lower",
        upper.tail,
        (0.88 * sign, 0.0, 1.45 + z_offset),
        parent=upper,
        connect=True,
    )
    hand = add_bone(
        edit_bones,
        f"hand.{side}",
        lower.tail,
        (1.03 * sign, 0.0, 1.45 + z_offset),
        parent=lower,
        connect=True,
    )
    add_hand_fingers(edit_bones, hand, side)
    return hand


def build_body_armature(collection):
    arm_data = bpy.data.armatures.new("metarig")
    arm_data.display_type = "OCTAHEDRAL"
    arm_data.show_names = True
    arm_obj = bpy.data.objects.new("metarig", arm_data)
    collection.objects.link(arm_obj)
    bpy.context.view_layer.objects.active = arm_obj
    bpy.ops.object.mode_set(mode="EDIT")
    eb = arm_data.edit_bones

    spine = add_bone(eb, "spine", (0.0, 0.0, 1.00), (0.0, 0.0, 1.14))
    spine001 = add_bone(eb, "spine.001", spine.tail, (0.0, 0.0, 1.28), parent=spine, connect=True)
    spine002 = add_bone(eb, "spine.002", spine001.tail, (0.0, 0.0, 1.42), parent=spine001, connect=True)
    spine003 = add_bone(eb, "spine.003", spine002.tail, (0.0, 0.0, 1.65), parent=spine002, connect=True)
    add_bone(eb, "spine.004", spine003.tail, (0.0, 0.0, 1.98), parent=spine003, connect=True)

    add_arm_chain(eb, spine003, "L")
    add_arm_chain(eb, spine003, "R")

    for side in ("L", "R"):
        sign = -1.0 if side == "L" else 1.0
        thigh = add_bone(eb, f"thigh.{side}", (0.13 * sign, 0.0, 0.96), (0.13 * sign, 0.02, 0.51), parent=spine, connect=False)
        shin = add_bone(eb, f"shin.{side}", thigh.tail, (0.13 * sign, 0.0, 0.08), parent=thigh, connect=True)
        foot = add_bone(eb, f"foot.{side}", shin.tail, (0.13 * sign, -0.13, 0.02), parent=shin, connect=True)
        add_bone(eb, f"toe.{side}", foot.tail, (0.13 * sign, -0.20, 0.02), parent=foot, connect=True)
        add_bone(eb, f"heel.02.{side}", (0.13 * sign, 0.06, 0.02), (0.13 * sign, 0.0, 0.02), parent=foot, connect=False)

    bpy.ops.object.mode_set(mode="OBJECT")
    return arm_obj


def build_fp_arms_armature(collection, body_armature):
    holder = bpy.data.objects.new("ScavengerModelArmsOnly", None)
    holder.empty_display_type = "PLAIN_AXES"
    holder.empty_display_size = 0.25
    holder.parent = body_armature
    collection.objects.link(holder)

    arm_data = bpy.data.armatures.new("metarig_fp")
    arm_data.display_type = "STICK"
    arm_data.show_names = True
    arm_obj = bpy.data.objects.new("metarig", arm_data)
    arm_obj.location = (0.0, 0.0, 0.0)
    arm_obj.parent = holder
    collection.objects.link(arm_obj)
    bpy.context.view_layer.objects.active = arm_obj
    bpy.ops.object.mode_set(mode="EDIT")
    eb = arm_data.edit_bones

    # First-person arms hierarchy starts directly at spine.003 under ScavengerModelArmsOnly/metarig
    spine003 = add_bone(eb, "spine.003", (0.0, 0.0, 1.42), (0.0, 0.0, 1.65))
    add_arm_chain(eb, spine003, "L")
    add_arm_chain(eb, spine003, "R")

    bpy.ops.object.mode_set(mode="OBJECT")
    return arm_obj


def main():
    clear_scene()
    scene = bpy.context.scene
    scene.render.fps = 30

    col = bpy.data.collections.new("LC_CleanRoom_PlayerRig")
    scene.collection.children.link(col)

    body = build_body_armature(col)
    build_fp_arms_armature(col, body)

    # Add a simple camera reference at standing eye height (~2.10 m in LC local frame)
    cam_data = bpy.data.cameras.new("CameraReference")
    cam_data.lens = 24.0
    cam_obj = bpy.data.objects.new("CameraContainer_Reference", cam_data)
    cam_obj.location = (0.0, -0.01, 1.85)
    cam_obj.rotation_euler = (1.5707963, 0.0, 0.0)
    cam_obj.parent = body
    col.objects.link(cam_obj)
    scene.camera = cam_obj

    bpy.ops.wm.save_as_mainfile(filepath=OUT_BLEND)
    print(f"Saved clean-room Blender template to {OUT_BLEND}")


if __name__ == "__main__":
    main()
