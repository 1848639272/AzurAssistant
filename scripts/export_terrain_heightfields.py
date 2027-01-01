#!/usr/bin/env python3
"""Export only explicitly named GLB Terrain nodes; never infer ground from props.

Format v2: {mapId}.json + {mapId}.f32.gz. First come little-endian float32
samples, row-major [increasing Unity Z, increasing Unity X], NaN means missing.
Then sparse 20-byte records preserve original source cells at discontinuous seams:
uint32 cellIndex followed by float32 h00,h10,h01,h11 (all little-endian).
"""
import argparse
import gzip
import hashlib
import json
import math
import re
import struct
from pathlib import Path

import numpy as np

MAPS = {
    "100000": ("unity_forestfield_art-complete.glb", 64,
               (8192 / 2100, 1039 * 8192 / 2100, -8192 / 2100, 1006 * 8192 / 2100)),
    "101000": ("unity_neutralfield_art-complete.glb", 334,
               (8192 / 2500, 650 * 8192 / 2500, -8192 / 2500, 1850 * 8192 / 2500)),
}
MAX_SAMPLES = 16_000_000


def verify_topology(vertices, triangles, spacing):
    minimum = vertices[:, [0, 2]].min(axis=0)
    coordinates = (vertices[:, [0, 2]] - minimum) / spacing
    rounded = np.rint(coordinates).astype(np.int64)
    if np.max(np.abs(coordinates - rounded)) > 1e-7:
        raise ValueError("Terrain is not aligned to its native XZ lattice")
    width, height = rounded.max(axis=0) + 1
    if width != 65 or height != 65 or len(vertices) != width * height:
        raise ValueError("Terrain must contain the observed complete 65x65 native lattice")
    if len(np.unique(rounded[:, 1] * width + rounded[:, 0])) != len(vertices):
        raise ValueError("Terrain contains duplicate/missing native lattice vertices")
    triangle_grid = np.rint((triangles[:, :, [0, 2]] - minimum) / spacing).astype(np.int64)
    cell = triangle_grid.min(axis=1)
    local = triangle_grid - cell[:, None, :]
    if np.any(local < 0) or np.any(local > 1):
        raise ValueError("Triangle spans more than one native Terrain cell")
    codes = np.sort(local[:, :, 0] + 2 * local[:, :, 1], axis=1)
    lower = np.all(codes == [0, 1, 2], axis=1)
    upper = np.all(codes == [1, 2, 3], axis=1)
    if not np.all(lower | upper):
        raise ValueError("Terrain triangle diagonal differs from x+z=1")
    identifiers = (cell[:, 1] * (width - 1) + cell[:, 0]) * 2 + upper.astype(np.int64)
    if len(identifiers) != 8192 or not np.array_equal(np.sort(identifiers), np.arange(8192)):
        raise ValueError("Terrain cells do not have exactly the two observed triangles")
    return "x+z=1"


def query_grid(grid, origin_x, origin_z, spacing, x, z, bilinear=False, overrides=None):
    gx, gz = (x - origin_x) / spacing, (z - origin_z) / spacing
    height, width = grid.shape
    if gx < 0 or gz < 0 or gx > width - 1 or gz > height - 1:
        return None
    ix, iz = min(int(math.floor(gx)), width - 2), min(int(math.floor(gz)), height - 2)
    def cell_corners(cx, cz):
        return list(map(float, (grid[cz, cx], grid[cz, cx + 1], grid[cz + 1, cx], grid[cz + 1, cx + 1])))
    h00, h10, h01, h11 = cell_corners(ix, iz)
    if bilinear:
        if not all(map(math.isfinite, (h00, h10, h01, h11))):
            return None
        tx, tz = gx - ix, gz - iz
        return ((1 - tx) * h00 + tx * h10) * (1 - tz) + ((1 - tx) * h01 + tx * h11) * tz
    xs, zs = [ix], [iz]
    if abs(gx - round(gx)) < 1e-9 and 0 < round(gx) < width - 1 and ix > 0:
        xs.append(ix - 1)
    if abs(gz - round(gz)) < 1e-9 and 0 < round(gz) < height - 1 and iz > 0:
        zs.append(iz - 1)
    values = []
    for cz in zs:
        for cx in xs:
            corners = cell_corners(cx, cz)
            if not all(map(math.isfinite, corners)):
                continue
            tx, tz = gx - cx, gz - cz
            for h00, h10, h01, h11 in (overrides or {}).get(cz * (width - 1) + cx, [corners]):
                if tx + tz <= 1:
                    values.append(h00 * (1 - tx - tz) + h10 * tx + h01 * tz)
                else:
                    values.append(h11 * (tx + tz - 1) + h01 * (1 - tx) + h10 * (1 - tz))
    return max(values) if values else None


def sha256_file(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


class Glb:
    def __init__(self, path):
        self.path = Path(path)
        self.stream = self.path.open("rb")
        magic, version, size = struct.unpack("<4sII", self.stream.read(12))
        if magic != b"glTF" or version != 2 or size != self.path.stat().st_size:
            raise ValueError("Invalid GLB header")
        self.doc = None
        self.bin_start = self.bin_size = None
        while self.stream.tell() < size:
            length, kind = struct.unpack("<II", self.stream.read(8))
            start = self.stream.tell()
            if kind == 0x4E4F534A:
                self.doc = json.loads(self.stream.read(length))
            elif kind == 0x004E4942:
                self.bin_start, self.bin_size = start, length
                self.stream.seek(length, 1)
            else:
                self.stream.seek(length, 1)
        if self.doc is None or self.bin_start is None:
            raise ValueError("GLB requires JSON and BIN chunks")

    def accessor(self, index):
        a = self.doc["accessors"][index]
        if "sparse" in a or a.get("normalized", False):
            raise ValueError("Sparse/normalized Terrain accessors are not supported")
        view = self.doc["bufferViews"][a["bufferView"]]
        if view.get("buffer", 0) != 0:
            raise ValueError("Terrain must reference embedded BIN")
        dtype = np.dtype({5121: "u1", 5123: "<u2", 5125: "<u4", 5126: "<f4"}[a["componentType"]])
        components = {"SCALAR": 1, "VEC3": 3}[a["type"]]
        item_size = dtype.itemsize * components
        stride = view.get("byteStride", item_size)
        offset = a.get("byteOffset", 0)
        size = (a["count"] - 1) * stride + item_size
        if a["count"] <= 0 or stride < item_size or offset + size > view["byteLength"]:
            raise ValueError("Invalid Terrain accessor range")
        absolute = view.get("byteOffset", 0) + offset
        if absolute + size > self.bin_size:
            raise ValueError("Terrain accessor outside BIN")
        self.stream.seek(self.bin_start + absolute)
        raw = self.stream.read(size)
        if len(raw) != size:
            raise ValueError("Truncated Terrain accessor")
        return np.ndarray((a["count"], components), dtype=dtype, buffer=raw,
                          strides=(stride, dtype.itemsize)).copy()

    def terrain(self):
        doc = self.doc
        parents = {}
        for i, node in enumerate(doc["nodes"]):
            for child in node.get("children", []):
                if child in parents:
                    raise ValueError("Multiple node parents")
                parents[child] = i
        roots = set(doc["scenes"][doc.get("scene", 0)].get("nodes", []))
        output = []
        for node_id, node in enumerate(doc["nodes"]):
            if not re.fullmatch(r"terrain_[0-9]+_[0-9]+", node.get("name", "")):
                continue
            current = node_id
            visited = set()
            while True:
                if current in visited:
                    raise ValueError("Terrain parent cycle")
                visited.add(current)
                ancestor = doc["nodes"][current]
                if any(k in ancestor for k in ("matrix", "translation", "rotation", "scale")):
                    raise ValueError("Unexpected Terrain/ancestor transform: " + ancestor.get("name", ""))
                if current not in parents:
                    if current not in roots:
                        raise ValueError("Terrain outside active scene")
                    break
                current = parents[current]
            mesh_id = node["mesh"]
            mesh = doc["meshes"][mesh_id]
            if mesh.get("name") != node["name"]:
                raise ValueError("Terrain node/mesh name mismatch: " + node["name"])
            for primitive in mesh["primitives"]:
                if primitive.get("mode", 4) != 4:
                    raise ValueError("Terrain requires TRIANGLES")
                vertices = self.accessor(primitive["attributes"]["POSITION"]).astype(np.float64)
                if vertices.shape[1] != 3 or not np.isfinite(vertices).all():
                    raise ValueError("Nonfinite Terrain POSITION")
                vertices[:, 0] *= -1  # GLB left/right conversion back to Unity world X.
                indices = self.accessor(primitive["indices"]).reshape(-1).astype(np.int64)
                if len(indices) % 3 or np.min(indices) < 0 or np.max(indices) >= len(vertices):
                    raise ValueError("Invalid Terrain triangle indices")
                triangles = vertices[indices.reshape(-1, 3)]
                native = []
                for axis in (0, 2):
                    steps = np.diff(np.unique(vertices[:, axis]))
                    if len(steps):
                        native.append(float(np.min(steps[steps > 1e-7])))
                diagonal = verify_topology(vertices, triangles, min(native))
                output.append((vertices, triangles, {
                    "nodeIndex": node_id, "nodeName": node["name"], "meshIndex": mesh_id,
                    "meshName": mesh.get("name"), "vertexCount": len(vertices),
                    "triangleCount": len(triangles), "nativeSpacingMeters": native,
                    "triangleDiagonal": diagonal,
                    "boundsXYZ": [vertices.min(axis=0).tolist(), vertices.max(axis=0).tolist()],
                    "firstPositionUnity": vertices[0].tolist(),
                    "firstTriangleIndices": indices[:3].tolist(),
                }))
        self.stream.close()
        if not output:
            raise ValueError("No exact Terrain node names found")
        return output


def rasterize(triangles, origin_x, origin_z, spacing, width, height):
    result = np.full(width * height, np.nan, dtype=np.float32)
    hits = np.zeros(width * height, dtype=np.uint32)
    degenerate = 0
    for start in range(0, len(triangles), 8192):
        t = triangles[start:start + 8192]
        x, z, y = t[:, :, 0], t[:, :, 2], t[:, :, 1]
        denominator = (z[:, 1] - z[:, 2]) * (x[:, 0] - x[:, 2]) + (x[:, 2] - x[:, 1]) * (z[:, 0] - z[:, 2])
        valid = np.abs(denominator) > 1e-12
        degenerate += int((~valid).sum())
        x, z, y, denominator = x[valid], z[valid], y[valid], denominator[valid]
        if not len(x):
            continue
        lo_x = np.maximum(0, np.ceil((x.min(axis=1) - origin_x) / spacing - 1e-9).astype(np.int64))
        hi_x = np.minimum(width - 1, np.floor((x.max(axis=1) - origin_x) / spacing + 1e-9).astype(np.int64))
        lo_z = np.maximum(0, np.ceil((z.min(axis=1) - origin_z) / spacing - 1e-9).astype(np.int64))
        hi_z = np.minimum(height - 1, np.floor((z.max(axis=1) - origin_z) / spacing + 1e-9).astype(np.int64))
        max_x = max(0, int(np.max(hi_x - lo_x + 1)))
        max_z = max(0, int(np.max(hi_z - lo_z + 1)))
        if max_x * max_z > 4096:
            raise ValueError("Unexpectedly large triangle footprint")
        for dz in range(max_z):
            for dx in range(max_x):
                ix, iz = lo_x + dx, lo_z + dz
                px, pz = origin_x + ix * spacing, origin_z + iz * spacing
                a = ((z[:, 1] - z[:, 2]) * (px - x[:, 2]) + (x[:, 2] - x[:, 1]) * (pz - z[:, 2])) / denominator
                b = ((z[:, 2] - z[:, 0]) * (px - x[:, 2]) + (x[:, 0] - x[:, 2]) * (pz - z[:, 2])) / denominator
                c = 1 - a - b
                keep = (ix <= hi_x) & (iz <= hi_z) & (a >= -1e-8) & (b >= -1e-8) & (c >= -1e-8)
                offsets = iz[keep] * width + ix[keep]
                values = (a * y[:, 0] + b * y[:, 1] + c * y[:, 2])[keep].astype(np.float32)
                np.fmax.at(result, offsets, values)
                np.add.at(hits, offsets, 1)
    return result.reshape(height, width), hits.reshape(height, width), degenerate


def reference_height(triangles, x, z):
    a, b, c = triangles[:, 0], triangles[:, 1], triangles[:, 2]
    denominator = (b[:, 2] - c[:, 2]) * (a[:, 0] - c[:, 0]) + (c[:, 0] - b[:, 0]) * (a[:, 2] - c[:, 2])
    valid = np.abs(denominator) > 1e-12
    a, b, c, denominator = a[valid], b[valid], c[valid], denominator[valid]
    u = ((b[:, 2] - c[:, 2]) * (x - c[:, 0]) + (c[:, 0] - b[:, 0]) * (z - c[:, 2])) / denominator
    v = ((c[:, 2] - a[:, 2]) * (x - c[:, 0]) + (a[:, 0] - c[:, 0]) * (z - c[:, 2])) / denominator
    keep = (u >= -1e-8) & (v >= -1e-8) & (1 - u - v >= -1e-8)
    if not keep.any():
        return None
    return float(np.max((u * a[:, 1] + v * b[:, 1] + (1 - u - v) * c[:, 1])[keep]))


def self_test():
    low = np.array([[[0, 0, 0], [2, 2, 0], [0, 4, 2]]], dtype=float)
    high = low.copy()
    high[:, :, 1] += 10
    grid, _, _ = rasterize(np.concatenate([low, high]), 0, 0, 1, 4, 4)
    assert grid[0, 0] == 10 and grid[1, 1] == 13
    assert np.isnan(grid[2, 2]) and np.isnan(grid[3, 3])
    assert reference_height(low, 0.5, 0.5) == 1.5
    offset_grid, _, _ = rasterize(low, 0.5, 0.5, 0.5, 3, 3)
    assert offset_grid[0, 0] == 1.5  # A nearest-vertex fill would be wrong here.
    nonplanar = np.array([[10, 14], [22, 30]], dtype=np.float32)
    assert query_grid(nonplanar, 0, 0, 1, 0.25, 0.75) == 20
    assert query_grid(nonplanar, 0, 0, 1, 0.25, 0.75, bilinear=True) == 20.75
    assert query_grid(nonplanar, 0, 0, 1, 0.75, 0.75) == 24
    print("self-test: subvertex barycentrics, original diagonal, bilinear difference, top overlap, missing footprint PASS", flush=True)


def export(source, output, map_id, max_spacing, inspect_only):
    filename, expected_blocks, transform = MAPS[map_id]
    path = source / filename
    glb = Glb(path)
    counts = {k: len(glb.doc.get(k, [])) for k in ("nodes", "meshes")}
    blocks = glb.terrain()
    if len(blocks) != expected_blocks:
        raise ValueError(f"Terrain block count changed: {len(blocks)} != {expected_blocks}")
    vertices = np.concatenate([b[0] for b in blocks])
    triangles = np.concatenate([b[1] for b in blocks])
    minimum, maximum = vertices.min(axis=0), vertices.max(axis=0)
    native = min(s for b in blocks for s in b[2]["nativeSpacingMeters"])
    spacing = native / math.ceil(native / max_spacing)
    origin_x, origin_z = float(minimum[0]), float(minimum[2])
    width = int(math.ceil((maximum[0] - origin_x) / spacing - 1e-9)) + 1
    height = int(math.ceil((maximum[2] - origin_z) / spacing - 1e-9)) + 1
    if width < 2 or height < 2 or width * height > MAX_SAMPLES:
        raise ValueError("Heightfield dimensions exceed limits")
    print(json.dumps({"mapId": map_id, "sourceCounts": counts, "terrainBlocks": len(blocks),
                      "firstBlock": blocks[0][2], "lastBlock": blocks[-1][2],
                      "terrainBoundsXYZ": [minimum.tolist(), maximum.tolist()],
                      "nativeSpacingMeters": native, "spacing": spacing, "dimensions": [width, height]}, ensure_ascii=True), flush=True)
    if inspect_only:
        return
    grid, hits, degenerate = rasterize(triangles, origin_x, origin_z, spacing, width, height)
    finite = np.isfinite(grid)
    if not finite.any() or np.isinf(grid).any():
        raise ValueError("Invalid raster output")
    vertex_ix = np.rint((vertices[:, 0] - origin_x) / spacing).astype(np.int64)
    vertex_iz = np.rint((vertices[:, 2] - origin_z) / spacing).astype(np.int64)
    source_vertex_error = float(np.max(np.abs(grid[vertex_iz, vertex_ix].astype(float) - vertices[:, 1])))
    ownership = np.zeros((height - 1, width - 1), dtype=np.uint16)
    for _, _, block in blocks:
        lo, hi = np.array(block["boundsXYZ"])
        ix0, iz0 = np.rint((lo[[0, 2]] - [origin_x, origin_z]) / spacing).astype(int)
        ix1, iz1 = np.rint((hi[[0, 2]] - [origin_x, origin_z]) / spacing).astype(int)
        ownership[iz0:iz1, ix0:ix1] += 1
    override_arrays = []
    override_lookup = {}
    record_dtype = np.dtype([("cell", "<u4"), ("corners", "<f4", (4,))])
    for _, block_triangles, block in blocks:
        lo, hi = np.array(block["boundsXYZ"])
        ix0, iz0 = np.rint((lo[[0, 2]] - [origin_x, origin_z]) / spacing).astype(int)
        ix1, iz1 = np.rint((hi[[0, 2]] - [origin_x, origin_z]) / spacing).astype(int)
        local, _, _ = rasterize(block_triangles, float(lo[0]), float(lo[2]), spacing, ix1 - ix0 + 1, iz1 - iz0 + 1)
        corners = np.stack((local[:-1, :-1], local[:-1, 1:], local[1:, :-1], local[1:, 1:]), axis=-1)
        global_corners = np.stack((grid[iz0:iz1, ix0:ix1], grid[iz0:iz1, ix0 + 1:ix1 + 1],
                                   grid[iz0 + 1:iz1 + 1, ix0:ix1], grid[iz0 + 1:iz1 + 1, ix0 + 1:ix1 + 1]), axis=-1)
        needs_override = np.any(corners != global_corners, axis=-1) | (ownership[iz0:iz1, ix0:ix1] > 1)
        lz, lx = np.nonzero(needs_override)
        records = np.empty(len(lz), dtype=record_dtype)
        records["cell"] = (lz + iz0) * (width - 1) + lx + ix0
        records["corners"] = corners[lz, lx]
        override_arrays.append(records)
        for record in records:
            override_lookup.setdefault(int(record["cell"]), []).append(record["corners"].astype(float).tolist())
    overrides = np.concatenate(override_arrays)
    if len(overrides) > 2_000_000:
        raise ValueError("Sparse original-cell records exceed loader limits")
    overrides = overrides[np.argsort(overrides["cell"], kind="stable")]
    # Verify one interior grid point per block against independent full-triangle tests.
    probes = []
    max_error = 0.0
    for _, _, block in blocks:
        lo, hi = np.array(block["boundsXYZ"])
        ix = int(round(((lo[0] + hi[0]) / 2 - origin_x) / spacing))
        iz = int(round(((lo[2] + hi[2]) / 2 - origin_z) / spacing))
        x, z = origin_x + ix * spacing, origin_z + iz * spacing
        candidates = [b[1] for b in blocks if b[2]["boundsXYZ"][0][0] - 1e-7 <= x <= b[2]["boundsXYZ"][1][0] + 1e-7
                      and b[2]["boundsXYZ"][0][2] - 1e-7 <= z <= b[2]["boundsXYZ"][1][2] + 1e-7]
        reference = reference_height(np.concatenate(candidates), x, z)
        actual = float(grid[iz, ix])
        if reference is None:
            if not math.isnan(actual):
                raise AssertionError("Filled missing Terrain")
        else:
            error = abs(actual - reference)
            max_error = max(max_error, error)
            if not math.isfinite(actual) or error > 0.0001:
                raise AssertionError("Raster/reference height mismatch")
        if len(probes) < 8:
            probes.append({"unityXZ": [x, z], "height": reference, "storedHeight": actual})
    valid_cells = finite[:-1, :-1] & finite[1:, :-1] & finite[:-1, 1:] & finite[1:, 1:]
    random = np.random.default_rng(20261223)
    random_probes = []
    triangle_errors, bilinear_errors = [], []
    for _, _, block in blocks:
        lo, hi = np.array(block["boundsXYZ"])
        for probe_index in range(28):
            # Include random interiors plus exact/near block edges where shared vertices can disagree.
            x, z = random.uniform(lo[[0, 2]] + spacing, hi[[0, 2]] - spacing)
            if probe_index >= 16:
                edge, variant = divmod(probe_index - 16, 3)
                axis, side = divmod(edge, 2)
                distance = (0, 0.05, 0.95)[variant] * spacing
                value = lo[[0, 2]][axis] + distance if side == 0 else hi[[0, 2]][axis] - distance
                if axis == 0:
                    x = value
                else:
                    z = value
            candidates = [b[1] for b in blocks if b[2]["boundsXYZ"][0][0] <= x <= b[2]["boundsXYZ"][1][0]
                          and b[2]["boundsXYZ"][0][2] <= z <= b[2]["boundsXYZ"][1][2]]
            reference = reference_height(np.concatenate(candidates), x, z)
            exact = query_grid(grid, origin_x, origin_z, spacing, x, z, overrides=override_lookup)
            bilinear = query_grid(grid, origin_x, origin_z, spacing, x, z, bilinear=True)
            if reference is None or exact is None:
                raise AssertionError(f"Missing Terrain probe at {(x, z)}: reference={reference}, triangle={exact}, bilinear={bilinear}")
            triangle_error = abs(exact - reference)
            if triangle_error > 0.0001:
                raise AssertionError(f"Native-triangle query differs from original GLB at {(x, z)}: {exact} vs {reference}")
            triangle_errors.append(triangle_error)
            if bilinear is not None:
                bilinear_errors.append(abs(bilinear - reference))
            if len(random_probes) < 8:
                random_probes.append({"unityXZ": [float(x), float(z)], "height": reference,
                                      "triangleHeight": exact, "bilinearHeight": bilinear})
    twist = grid[:-1, :-1].astype(np.float64) + grid[1:, 1:] - grid[:-1, 1:] - grid[1:, :-1]
    # For this diagonal the exact worst difference is |h00+h11-h10-h01|/4 at cell center.
    bilinear_global_max = float(np.max(np.abs(twist[valid_cells])) / 4)
    worst_flat = int(np.argmax(np.where(valid_cells, np.abs(twist), -1)))
    worst_iz, worst_ix = np.unravel_index(worst_flat, twist.shape)
    worst_x, worst_z = origin_x + (worst_ix + 0.5) * spacing, origin_z + (worst_iz + 0.5) * spacing
    worst_candidates = [b[1] for b in blocks if b[2]["boundsXYZ"][0][0] <= worst_x <= b[2]["boundsXYZ"][1][0]
                        and b[2]["boundsXYZ"][0][2] <= worst_z <= b[2]["boundsXYZ"][1][2]]
    worst_reference = reference_height(np.concatenate(worst_candidates), worst_x, worst_z)
    worst_triangle = query_grid(grid, origin_x, origin_z, spacing, worst_x, worst_z, overrides=override_lookup)
    worst_bilinear = query_grid(grid, origin_x, origin_z, spacing, worst_x, worst_z, bilinear=True)
    if abs(worst_reference - worst_triangle) > 0.0001:
        raise AssertionError("Worst-cell native-triangle query does not agree with original Terrain")
    worst_probe = {"unityXZ": [float(worst_x), float(worst_z)], "height": worst_reference,
                   "triangleHeight": worst_triangle, "bilinearHeight": worst_bilinear}
    grid_raw = grid.astype("<f4").tobytes(order="C")
    raw = grid_raw + overrides.tobytes(order="C")
    output.mkdir(parents=True, exist_ok=True)
    data_name = map_id + ".f32.gz"
    data_path = output / data_name
    # Stable gzip output makes repeated extraction byte-for-byte reproducible.
    data_path.write_bytes(gzip.compress(raw, compresslevel=9, mtime=0))
    x_scale, x_offset, y_scale, y_offset = transform
    world_max_x = origin_x + (width - 1) * spacing
    world_max_z = origin_z + (height - 1) * spacing
    meta = {
        "format": "azur-terrain-heightfield-v2", "mapId": map_id,
        "dataFile": data_name, "encoding": "gzip-f32-grid-u32-cell-f32x4-le", "missing": "NaN",
        "cellOverrideCount": len(overrides),
        "width": width, "height": height, "originX": origin_x, "originZ": origin_z,
        "triangleDiagonal": "x+z=1", "queryInterpolation": "native-triangles",
        "cellMeters": spacing, "worldBounds": [origin_x, origin_z, world_max_x, world_max_z],
        "terrainBoundsXYZ": [minimum.tolist(), maximum.tolist()],
        "canvasTransform": {"xScale": x_scale, "xOffset": x_offset, "yScale": y_scale, "yOffset": y_offset},
        "canvasBounds": [min(origin_x * x_scale + x_offset, world_max_x * x_scale + x_offset),
                         min(origin_z * y_scale + y_offset, world_max_z * y_scale + y_offset),
                         max(origin_x * x_scale + x_offset, world_max_x * x_scale + x_offset),
                         max(origin_z * y_scale + y_offset, world_max_z * y_scale + y_offset)],
        "source": {"file": filename, "bytes": path.stat().st_size, "sha256": sha256_file(path),
                   "counts": counts, "coordinateConversion": "Unity XYZ = (-GLB.x, GLB.y, GLB.z)",
                   "selection": "exact node name regex ^terrain_[0-9]+_[0-9]+$; no node/ancestor transforms"},
        "dataSha256": sha256_file(data_path), "rawSha256": hashlib.sha256(raw).hexdigest(),
        "statistics": {"terrainBlocks": len(blocks), "vertices": len(vertices), "triangles": len(triangles),
                       "degenerateProjectedTriangles": degenerate, "nativeMinSpacingMeters": native,
                       "samples": grid.size, "validSamples": int(finite.sum()), "missingSamples": int((~finite).sum()),
                       "validBilinearCells": int(valid_cells.sum()), "multipleTriangleHits": int((hits > 1).sum()),
                       "maxTriangleHits": int(hits.max()), "minHeight": float(grid[finite].min()),
                       "maxHeight": float(grid[finite].max()), "rawBytes": len(raw),
                       "gzipBytes": data_path.stat().st_size, "referenceProbes": len(blocks),
                       "referenceMaxErrorMeters": max_error, "sharedVertexMaxTopDifferenceMeters": source_vertex_error,
                       "cellOverrideRecords": len(overrides), "cellOverrideCells": len(override_lookup),
                       "overlappingInteriorCells": int(np.sum(ownership > 1)), "gridBytes": len(grid_raw),
                       "randomProbeSeed": 20261223, "randomInteriorAndEdgeProbes": len(triangle_errors),
                       "bilinearComparisonProbes": len(bilinear_errors),
                       "bilinearMissingEdgeProbes": len(triangle_errors) - len(bilinear_errors),
                       "triangleQueryMaxErrorMeters": max(triangle_errors),
                       "bilinearRandomMaxErrorMeters": max(bilinear_errors),
                       "bilinearRandomRmsErrorMeters": float(np.sqrt(np.mean(np.square(bilinear_errors)))),
                       "bilinearMaxCellTwistQuarterMeters": bilinear_global_max,
                       "bilinearWorstTwistProbeDeviationMeters": abs(worst_reference - worst_bilinear),
                       "nonplanarCells": int(np.sum(np.abs(twist[valid_cells]) > 1e-6))},
        "interpolation": "triangle barycentric at samples; maximum height on overlaps; native x+z=1 triangles for queries; all four samples must be finite even for bilinear comparisons",
        "transformFormula": ("canvas=((unityX+1039)*8192/2100,(1006-unityZ)*8192/2100)" if map_id == "100000"
                             else "canvas=((unityX+650)*8192/2500,(1850-unityZ)*8192/2500)"),
        "probes": random_probes, "worstBilinearDeviationProbe": worst_probe,
        "vertexProbes": probes, "blocks": [b[2] for b in blocks],
    }
    (output / (map_id + ".json")).write_text(json.dumps(meta, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    print(json.dumps({"mapId": map_id, **meta["statistics"], "sourceSha256": meta["source"]["sha256"],
                      "dataSha256": meta["dataSha256"]}), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-dir", type=Path, required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    parser.add_argument("--map", choices=list(MAPS), action="append")
    parser.add_argument("--max-spacing", type=float, default=4.0)
    parser.add_argument("--inspect-only", action="store_true")
    args = parser.parse_args()
    if not math.isfinite(args.max_spacing) or not 0 < args.max_spacing <= 4:
        parser.error("--max-spacing must be finite and in (0, 4]")
    self_test()
    for map_id in args.map or MAPS:
        export(args.source_dir, args.output_dir, map_id, args.max_spacing, args.inspect_only)


if __name__ == "__main__":
    main()
