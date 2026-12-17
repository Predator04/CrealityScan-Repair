"""Mesh analysis + repair engine for 3D scan cleanup.

Pure geometry (no ML). open3d for cleanup, pymeshlab for hole filling,
trimesh for analysis and I/O. This is the tool layer the LLM agent drives.
"""
from __future__ import annotations

import os
import tempfile
from dataclasses import dataclass, field, asdict

import numpy as np
import trimesh


# --------------------------------------------------------------------------
# Analysis
# --------------------------------------------------------------------------
@dataclass
class MeshReport:
    path: str = ""
    vertices: int = 0
    faces: int = 0
    watertight: bool = False
    boundary_edges: int = 0
    holes: int = 0
    non_manifold_edges: int = 0
    degenerate_faces: int = 0
    bbox: list = field(default_factory=list)
    volume: float = 0.0
    is_empty: bool = True

    def to_dict(self) -> dict:
        return asdict(self)

    def summary(self) -> str:
        if self.is_empty:
            return "empty mesh"
        return (
            f"verts={self.vertices} faces={self.faces} watertight={self.watertight} "
            f"holes={self.holes} boundary_edges={self.boundary_edges} "
            f"non_manifold_edges={self.non_manifold_edges} degenerate={self.degenerate_faces}"
        )


def _sorted_edge_counts(m: trimesh.Trimesh):
    """Return (unique_edges [n,2], counts [n]) for the mesh's face edges."""
    if len(m.edges) == 0:
        return np.empty((0, 2), dtype=int), np.empty(0, dtype=int)
    sorted_edges = np.sort(m.edges, axis=1)
    return np.unique(sorted_edges, axis=0, return_counts=True)


def _boundary_edges(m: trimesh.Trimesh) -> np.ndarray:
    unique, counts = _sorted_edge_counts(m)
    return unique[counts == 1]


def _non_manifold_edges(m: trimesh.Trimesh) -> np.ndarray:
    unique, counts = _sorted_edge_counts(m)
    return unique[counts > 2]


def _count_holes(m: trimesh.Trimesh) -> int:
    """Number of connected boundary loops (dict union-find; O(boundary) memory)."""
    be = _boundary_edges(m)
    if len(be) == 0:
        return 0
    parent: dict[int, int] = {int(v): int(v) for v in np.unique(be.flatten())}

    def find(x: int) -> int:
        root = x
        while parent[root] != root:
            root = parent[root]
        while parent[x] != x:
            nxt = parent[x]
            parent[x] = root
            x = nxt
        return root

    for a, b in be:
        ra, rb = find(int(a)), find(int(b))
        if ra != rb:
            parent[max(ra, rb)] = min(ra, rb)
    return len({find(v) for v in parent})


def _degenerate_faces(m: trimesh.Trimesh) -> np.ndarray:
    try:
        return m.faces[m.area_faces <= 1e-12]
    except Exception:
        return np.empty((0, 3), dtype=int)


def analyze(path: str) -> MeshReport:
    """Load a mesh and produce a quality report."""
    r = MeshReport(path=path, is_empty=True)
    try:
        m = trimesh.load(path, process=False)
    except Exception:
        return r

    if isinstance(m, trimesh.Scene):
        geoms = list(m.geometry.values())
        m = max(geoms, key=lambda g: len(g.vertices) if hasattr(g, "vertices") else 0) if geoms else None
    if m is None or not isinstance(m, trimesh.Trimesh) or len(m.vertices) == 0:
        return r

    r.is_empty = False
    r.vertices = int(len(m.vertices))
    r.faces = int(len(m.faces))
    r.watertight = bool(m.is_watertight)
    r.boundary_edges = int(len(_boundary_edges(m)))
    r.holes = _count_holes(m)
    r.non_manifold_edges = int(len(_non_manifold_edges(m)))
    r.degenerate_faces = int(len(_degenerate_faces(m)))
    b = m.bounds
    r.bbox = [float(x) for x in b.flatten().tolist()] if len(b) else []
    try:
        r.volume = float(m.volume) if m.is_watertight else 0.0
    except Exception:
        r.volume = 0.0
    return r


# --------------------------------------------------------------------------
# Repair operations
# --------------------------------------------------------------------------
def repair(path: str, ops: dict | None = None, out: str | None = None) -> tuple[str, MeshReport]:
    """Apply repair operations. Returns (output_path, after_report).

    ops keys (all optional):
        remove_duplicates: bool (default True)
        remove_degenerate: bool (default True)
        fix_normals:       bool (default True)
        fill_holes:        int  (0=off, -1=all, N=max perimeter edges)
        smooth:            int  (taubin iterations, 0=off)
        decimate_target:   int  (target face count, 0=off)
    """
    import open3d as o3d

    ops = ops or {}
    m = trimesh.load(path, process=False)
    if isinstance(m, trimesh.Scene):
        geoms = list(m.geometry.values())
        m = max(geoms, key=lambda g: len(g.vertices) if hasattr(g, "vertices") else 0) if geoms else None
    if m is None or not isinstance(m, trimesh.Trimesh) or len(m.vertices) == 0:
        raise ValueError("no valid mesh in " + path)

    o3 = trimesh_to_o3d(m)
    if ops.get("remove_duplicates", True):
        o3 = o3.remove_duplicated_vertices()   # returns new mesh
        o3 = o3.remove_duplicated_triangles()
    if ops.get("remove_degenerate", True):
        o3 = o3.remove_degenerate_triangles()
        o3 = o3.remove_non_manifold_edges()
    if ops.get("fix_normals", True):
        o3.orient_triangles()                  # in-place, returns bool
    o3 = o3.remove_duplicated_vertices()
    m2 = o3d_to_trimesh(o3)

    fill = int(ops.get("fill_holes", 0))
    if fill != 0:
        m2 = _fill_holes(m2, max_edges=fill)

    smooth = int(ops.get("smooth", 0))
    if smooth > 0:
        o3 = trimesh_to_o3d(m2)
        o3 = o3.filter_smooth_taubin(number_of_iterations=smooth)
        o3.compute_vertex_normals()
        m2 = o3d_to_trimesh(o3)

    target = int(ops.get("decimate_target", 0))
    if target > 0 and len(m2.faces) > target:
        o3 = trimesh_to_o3d(m2)
        o3 = o3.simplify_quadric_decimation(target_number_of_triangles=min(target, len(o3.triangles)))
        o3.compute_vertex_normals()
        m2 = o3d_to_trimesh(o3)

    if ops.get("orient"):
        m2 = orient_to_print(m2)

    if len(m2.faces) and ops.get("fix_normals", True):
        m2.fix_normals()

    if out is None:
        out = _next_to(path, suffix="_repaired")
    _export(m2, out)
    return out, analyze(out)


def _fill_holes(m: trimesh.Trimesh, max_edges: int) -> trimesh.Trimesh:
    """Fill boundary holes with fan triangulation (pure numpy, headless-safe).

    Walks boundary *edges* (not vertices) so loops that share a vertex
    (pinch points / branching boundaries) are each filled. Each loop gets a
    centroid vertex on the loop's best-fit plane, fanned to the boundary.
    max_edges: -1 = all holes, N = skip loops longer than N edges.
    """
    be = _boundary_edges(m)
    if len(be) == 0:
        return m

    # boundary edges as an undirected edge set + adjacency
    edge_set: set[tuple[int, int]] = set()
    adj: dict[int, list[int]] = {}
    for a, b in be:
        a, b = int(a), int(b)
        e = (a, b) if a < b else (b, a)
        edge_set.add(e)
        adj.setdefault(a, []).append(b)
        adj.setdefault(b, []).append(a)

    # walk edges into closed loops (each edge belongs to exactly one loop)
    visited_edges: set[tuple[int, int]] = set()
    loops: list[list[int]] = []
    for start_edge in list(edge_set):
        if start_edge in visited_edges:
            continue
        loop = [start_edge[0]]
        prev, cur = start_edge[0], start_edge[1]
        visited_edges.add(start_edge)
        while cur != loop[0]:
            loop.append(cur)
            nxt = None
            for nb in adj.get(cur, []):
                e = (cur, nb) if cur < nb else (nb, cur)
                if e not in visited_edges:
                    nxt = nb
                    visited_edges.add(e)
                    break
            if nxt is None:
                break  # open loop (shouldn't happen); guard
            prev, cur = cur, nxt
        if len(loop) >= 3:
            loops.append(loop)

    if not loops:
        return m

    verts = np.asarray(m.vertices).tolist()
    faces = np.asarray(m.faces).tolist()
    has_color = isinstance(m.visual, trimesh.visual.color.ColorVisuals)
    colors = np.asarray(m.visual.vertex_colors) if has_color else None
    added_colors: list[np.ndarray] = []

    for loop in loops:
        if max_edges > 0 and len(loop) > max_edges:
            continue
        # centroid of the loop — the arithmetic mean already lies on its best-fit plane
        c = np.asarray(m.vertices)[loop].mean(axis=0)
        ci = len(verts)
        verts.append(c.tolist())
        if colors is not None:
            added_colors.append(colors[loop].mean(axis=0))
        n = len(loop)
        for i in range(n):
            faces.append([ci, int(loop[i]), int(loop[(i + 1) % n])])

    out = trimesh.Trimesh(vertices=np.array(verts), faces=np.array(faces, dtype=np.int64), process=False)
    if colors is not None:
        out.visual.vertex_colors = (
            np.vstack([colors, np.array(added_colors)]) if added_colors else colors
        )
    return out


# --------------------------------------------------------------------------
# I/O helpers
# --------------------------------------------------------------------------
def trimesh_to_o3d(m: trimesh.Trimesh):
    import open3d as o3d
    o3m = o3d.geometry.TriangleMesh()
    o3m.vertices = o3d.utility.Vector3dVector(np.asarray(m.vertices, dtype=np.float64))
    o3m.triangles = o3d.utility.Vector3iVector(np.asarray(m.faces, dtype=np.int32))
    # only carry real per-vertex colors (ColorVisuals), not a texture synth
    if isinstance(m.visual, trimesh.visual.color.ColorVisuals) and m.visual.vertex_colors is not None:
        o3m.vertex_colors = o3d.utility.Vector3dVector(np.asarray(m.visual.vertex_colors)[:, :3] / 255.0)
    return o3m


def o3d_to_trimesh(o3m):
    import open3d as o3d
    verts = np.asarray(o3m.vertices)
    tris = np.asarray(o3m.triangles)
    m = trimesh.Trimesh(vertices=verts, faces=tris, process=False)
    if o3m.has_vertex_colors():
        m.visual.vertex_colors = (np.asarray(o3m.vertex_colors) * 255).astype(np.uint8)
    return m


def _next_to(path: str, suffix: str) -> str:
    root, ext = os.path.splitext(path)
    return root + suffix + ext


def _export(m: trimesh.Trimesh, path: str):
    ext = os.path.splitext(path)[1].lower()
    if ext == ".ply":
        m.export(path, encoding="ascii")  # ASCII so the plugin's parser stays trivial
    else:
        m.export(path)


def orient_to_print(m: trimesh.Trimesh) -> trimesh.Trimesh:
    """Align the mesh to its principal axes, flattest axis up, base on z=0."""
    verts = np.asarray(m.vertices, dtype=np.float64)
    if len(verts) < 3:
        return m
    center = verts.mean(axis=0)
    centered = verts - center
    cov = centered.T @ centered / len(verts)
    _, evecs = np.linalg.eigh(cov)  # ascending; evecs[:,0] = thinnest direction
    # new world axes X=evecs[:,1], Y=evecs[:,2], Z=evecs[:,0] (thinnest up)
    R = np.column_stack([evecs[:, 1], evecs[:, 2], evecs[:, 0]])
    if np.linalg.det(R) < 0:
        R[:, 0] *= -1  # keep a proper rotation
    new_verts = centered @ R
    new_verts[:, 2] -= new_verts[:, 2].min()
    out = trimesh.Trimesh(vertices=new_verts, faces=m.faces, process=False)
    if hasattr(m.visual, "vertex_colors") and m.visual.vertex_colors is not None:
        out.visual.vertex_colors = m.visual.vertex_colors
    return out
