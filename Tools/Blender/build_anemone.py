"""
Procedural host sea anemone for Sea Simulator: a bubble-tip anemone (Entacmaea quadricolor), the usual home of
the clownfish in the scene. Two shape variants share one small texture (Anemone.png) and so one material in Unity.

  Anemone_A, Anemone_B   ~0.35 m across, ~0.15 m high, ~8k triangles each

Anatomy (bottom to top):
  - pedal disc and column: a short, slightly lumpy stalk, wider at its foot (in the wild it grips a crevice in
    the rock, and only the tentacles show);
  - oral disc: a shallow bowl with the mouth at its centre;
  - tentacles: about 80, set on the disc in a sunflower (phyllotaxis) spiral, the inner ones short and upright,
    the outer ones long and spreading. Each is a tube that narrows, swells into the "bubble" typical of the
    species near its end, and closes on a small rounded tip.

Texture (256 x 512, Anemone.png): one vertical gradient read along V.
  v 0.00 - 0.20 : column (olive, darker at the foot)
  v 0.20 - 0.30 : oral disc (dark olive, the mouth darkest)
  v 0.30 - 1.00 : tentacles, base -> tip, as in the common brown form of the species: olive-brown stalk, the
                  bubble a paler, warmer tan, then the marks that give "quadricolor" its name: a narrow white
                  ring just below the tip and a small rose-red tip.
The dark tentacle bases also stand in for ambient occlusion where the tentacles crowd together.
Origin at the centre of the foot (z = 0 on the ground). Units: metres, Z up.

Run inside Blender (Text editor > Run, or through the Blender MCP), with OUT_DIR set to save the texture.
"""
import math
import random
import bpy
import bmesh
import numpy as np
from mathutils import Vector, noise

OUT_DIR = globals().get("OUT_DIR")
TEX_W, TEX_H = 256, 512
GOLDEN_ANGLE = math.pi * (3.0 - math.sqrt(5.0))


# ------------------------------------------------------------------------------------------------ helpers
class Builder:
    """Collects vertices with their UV and faces, then makes a mesh object."""

    def __init__(self):
        self.bm = bmesh.new()
        self.uv = self.bm.loops.layers.uv.new("UVMap")
        self.vuv = {}

    def vert(self, co, uv):
        v = self.bm.verts.new(co)
        self.vuv[v] = uv
        return v

    def face(self, verts):
        try:
            return self.bm.faces.new(verts)
        except ValueError:
            return None

    def finish(self, name):
        for f in self.bm.faces:
            for loop in f.loops:
                loop[self.uv].uv = self.vuv[loop.vert]
        old = bpy.data.objects.get(name)
        if old:
            me = old.data
            bpy.data.objects.remove(old, do_unlink=True)
            bpy.data.meshes.remove(me)
        me = bpy.data.meshes.new(name)
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        self.bm.normal_update()
        self.bm.to_mesh(me)
        self.bm.free()
        ob = bpy.data.objects.new(name, me)
        bpy.context.scene.collection.objects.link(ob)
        bpy.ops.object.select_all(action="DESELECT")
        ob.select_set(True)
        bpy.context.view_layer.objects.active = ob
        bpy.ops.object.shade_smooth()
        return ob


def frame(direction):
    d = Vector(direction).normalized()
    a = Vector((1, 0, 0)) if abs(d.x) < 0.9 else Vector((0, 1, 0))
    s = d.cross(a).normalized()
    return s, d.cross(s)


def uv_v(v):
    return (0.5, min(max(v, 0.0), 1.0))


# ------------------------------------------------------------------------------------------------ body
def column(b, rng, sides=18, rings=5, foot=0.10, top=0.12, height=0.05):
    """Pedal disc and column: a lumpy, slightly flaring stalk. Returns the top ring (for the oral disc)."""
    seed = rng.uniform(0, 100)
    grid = []
    for r in range(rings + 1):
        t = r / rings
        z = height * t
        # Wider at the foot (it grips the ground), a slight waist, then flaring to the disc.
        radius = foot * (1.08 - 0.25 * math.sin(math.pi * t)) + (top - foot) * t * t
        ring = []
        for k in range(sides):
            a = 2 * math.pi * k / sides
            d = Vector((math.cos(a), math.sin(a), 0))
            lump = 1.0 + 0.09 * noise.noise(d * 3.0 + Vector((0, 0, z * 30 + seed)))
            ring.append(b.vert(d * radius * lump + Vector((0, 0, z)), uv_v(0.02 + 0.17 * t)))
        grid.append(ring)
    for r0, r1 in zip(grid, grid[1:]):
        for k in range(sides):
            k2 = (k + 1) % sides
            b.face([r0[k], r0[k2], r1[k2], r1[k]])
    # Close the foot (it sits on the ground, rarely seen).
    centre = b.vert(Vector((0, 0, 0.002)), uv_v(0.0))
    for k in range(sides):
        b.face([grid[0][(k + 1) % sides], grid[0][k], centre])
    return grid[-1], height


def oral_disc(b, top_ring, height, sides=18):
    """A shallow bowl from the column's rim down to the mouth at its centre."""
    inner = []
    for k, v in enumerate(top_ring):
        p = v.co * 0.45
        p.z = height - 0.012
        inner.append(b.vert(p, uv_v(0.26)))
    for k in range(sides):
        k2 = (k + 1) % sides
        b.face([top_ring[k], top_ring[k2], inner[k2], inner[k]])
    mouth = b.vert(Vector((0, 0, height - 0.02)), uv_v(0.20))
    for k in range(sides):
        b.face([inner[k], inner[(k + 1) % sides], mouth])


# ------------------------------------------------------------------------------------------------ tentacles
def tentacle(b, root, direction, length, curl_axis, curl, bubble, sides=8):
    """
    A tube from `root` along a bending path: narrows, swells into the bubble near the end (if `bubble`), then
    closes on a rounded tip. UV v runs 0.32 (base) .. 1.0 (tip).
    """
    # (position along the tentacle, radius, v) - the bubble sits at 70-95 % of the length, its rounded shape
    # drawn by three rings.
    profile = [(0.0, 0.0090, 0.32), (0.35, 0.0070, 0.52), (0.62, 0.0058, 0.68)]
    if bubble:
        profile += [(0.74, 0.0095, 0.78), (0.86, 0.0112, 0.86), (0.95, 0.0080, 0.94)]
    else:
        profile += [(0.78, 0.0052, 0.80), (0.90, 0.0046, 0.88), (0.97, 0.0040, 0.94)]
    rings, centres = [], []
    pos = Vector(root)
    d = Vector(direction).normalized()
    prev_t = 0.0
    for t, radius, v in profile:
        # Walk forward and bend: each step turns the direction around the curl axis (gravity and current).
        step = (t - prev_t) * length
        if step > 0:
            d = (d + curl_axis * curl * step / length).normalized()
            pos = pos + d * step
        prev_t = t
        s, u = frame(d)
        ring = [b.vert(pos + (s * math.cos(2 * math.pi * k / sides) + u * math.sin(2 * math.pi * k / sides)) * radius, uv_v(v))
                for k in range(sides)]
        rings.append(ring)
        centres.append((pos.copy(), d.copy(), radius))
    for r0, r1 in zip(rings, rings[1:]):
        for k in range(sides):
            k2 = (k + 1) % sides
            b.face([r0[k], r0[k2], r1[k2], r1[k]])
    # Rounded tip: one more, smaller ring a little further on, then the end point (a dome, not a cone).
    p, d, radius = centres[-1]
    s, u = frame(d)
    dome = [b.vert(p + d * radius * 0.55 + (s * math.cos(2 * math.pi * k / sides) + u * math.sin(2 * math.pi * k / sides)) * radius * 0.7,
                   uv_v(0.97)) for k in range(sides)]
    for k in range(sides):
        k2 = (k + 1) % sides
        b.face([rings[-1][k], rings[-1][k2], dome[k2], dome[k]])
    tip = b.vert(p + d * radius * 0.85, uv_v(1.0))
    for k in range(sides):
        b.face([dome[k], dome[(k + 1) % sides], tip])


def anemone(name, seed, count=82):
    rng = random.Random(seed)
    b = Builder()
    top_ring, height = column(b, rng)
    oral_disc(b, top_ring, height)
    disc_radius = 0.115
    for i in range(count):
        # Sunflower spiral: even coverage of the disc, inner tentacles first.
        f = (i + 0.5) / count
        r = disc_radius * (0.18 + 0.82 * math.sqrt(f))
        a = i * GOLDEN_ANGLE + rng.uniform(-0.15, 0.15)
        outward = Vector((math.cos(a), math.sin(a), 0))
        # The disc dips toward the mouth: roots follow it.
        root = outward * r + Vector((0, 0, height - 0.012 * (1 - r / disc_radius)))
        # Inner tentacles stand up, outer ones spread and droop; each leans a little at random.
        spread = 0.15 + 0.85 * f
        direction = (Vector((0, 0, 1)) * (1.0 - 0.45 * spread) + outward * (0.2 + 0.8 * spread)
                     + Vector((rng.uniform(-0.3, 0.3), rng.uniform(-0.3, 0.3), 0)))
        length = (0.055 + 0.07 * f) * rng.uniform(0.8, 1.2)
        # Curl: outer tentacles bend down under their own weight, all of them wander a little to the side.
        side = outward.cross(Vector((0, 0, 1)))
        curl_axis = (Vector((0, 0, -1)) * (0.2 + 1.2 * spread) + side * rng.uniform(-0.9, 0.9)).normalized()
        tentacle(b, root, direction, length, curl_axis, curl=rng.uniform(0.5, 1.2) * (0.6 + spread),
                 bubble=rng.random() < 0.85)
    return b.finish(name)


# ------------------------------------------------------------------------------------------------ texture
def build_texture():
    """The colour gradient along V (see the header), with a little speckle so it does not look painted."""
    rng = np.random.default_rng(7)
    stops = [
        (0.00, (0.16, 0.12, 0.06)),   # foot, in the sand
        (0.19, (0.30, 0.25, 0.12)),   # column top, the same olive as the tentacle bases (it hides under them)
        (0.20, (0.18, 0.15, 0.06)),   # mouth
        (0.29, (0.30, 0.27, 0.12)),   # oral disc, olive
        (0.32, (0.16, 0.14, 0.06)),   # tentacle base, dark where they crowd
        (0.55, (0.42, 0.37, 0.18)),   # olive-brown stalk
        (0.70, (0.55, 0.45, 0.24)),   # warming toward the bubble
        (0.80, (0.68, 0.55, 0.32)),   # the bubble, a paler warm tan
        (0.88, (0.72, 0.58, 0.36)),
        (0.905, (0.95, 0.93, 0.86)),  # narrow white ring just below the tip
        (0.935, (0.95, 0.93, 0.86)),
        (0.96, (0.85, 0.30, 0.34)),   # rose-red tip
        (1.00, (0.80, 0.22, 0.28)),
    ]
    v = (np.arange(TEX_H) + 0.5) / TEX_H
    pos = [p for p, _ in stops]
    cols = np.array([c for _, c in stops])
    g = np.stack([np.interp(v, pos, cols[:, i]) for i in range(3)], axis=1)
    img = np.repeat(g[:, None, :], TEX_W, axis=1)
    img *= 0.92 + 0.16 * rng.random((TEX_H, TEX_W, 1))
    image = bpy.data.images.get("Anemone") or bpy.data.images.new("Anemone", TEX_W, TEX_H)
    image.scale(TEX_W, TEX_H)
    rgba = np.concatenate([np.clip(img, 0, 1), np.ones((TEX_H, TEX_W, 1))], axis=2).astype(np.float32)
    image.pixels.foreach_set(rgba.ravel())
    if OUT_DIR:
        image.filepath_raw = OUT_DIR + "\\Anemone.png"
        image.file_format = "PNG"
        image.save()
    return image


def material(image):
    mat = bpy.data.materials.get("Anemone") or bpy.data.materials.new("Anemone")
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    nt.links.new(bsdf.outputs[0], out.inputs["Surface"])
    tex = nt.nodes.new("ShaderNodeTexImage")
    tex.image = image
    nt.links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
    bsdf.inputs["Roughness"].default_value = 0.45
    # Soft, fleshy tentacles let some light through.
    if "Subsurface Weight" in bsdf.inputs:
        bsdf.inputs["Subsurface Weight"].default_value = 0.25
    return mat


# ------------------------------------------------------------------------------------------------ build
image = build_texture()
mat = material(image)
pieces = [anemone("Anemone_A", seed=21), anemone("Anemone_B", seed=34, count=78)]
info = {}
for i, ob in enumerate(pieces):
    ob.data.materials.clear()
    ob.data.materials.append(mat)
    ob.location = (0.5 * i, 0.0, 0.0)
    info[ob.name] = sum(len(p.vertices) - 2 for p in ob.data.polygons)
result = {"tris": info}
