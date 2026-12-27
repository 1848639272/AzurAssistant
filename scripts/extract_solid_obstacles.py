#!/usr/bin/env python3
"""Run with numpy, cffi and clang (Windows: lld-link): python -B scripts/extract_solid_obstacles.py GLB_DIRECTORY.

Ground runs are [canvasY, firstCanvasX, topCm, ...]. Suspended runs use
[canvasY, firstCanvasX, baseCm, topCm, ...] and may overlap across meshes.
Both store extrema of geometry clipped to the pixel, including its edges.
"""
import argparse
import gzip
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np
from cffi import FFI

from export_terrain_heightfields import Glb, MAPS, sha256_file

SIZE = 8192
OUTPUT = Path(__file__).resolve().parents[1] / 'AzurAssistant/assets/map/obstacles'
# Mesh names capture multi-material buildings and materials identify generic modules.
SOLID = re.compile(
    r'building|house_|roof|statue|sculpture|windmill|water_mills|townhall|mayor|commerce|'
    r'tower|pavilion|wall|_gate|bridge|temple|palace|aqueduct|_pillar|pyramid|'
    r'_hospital|_exchange|_restaurant_ruanke_\d|_gazebo|_factory|_dam_|_elevator_shaft|'
    r'neutralfield_module_|_mine_(lookout|frame|biglift)|_parapet', re.I)
# Match meshes only: e.g. the exchange building shares airship materials.
FLOATING = re.compile(r'_forestfield_floatingisland_|_neutralfield_airship_(?:platform|woodplatform)_', re.I)
RUIN = re.compile(r'_dragonbornruin_|_forestfield_remains_|_common_floor_03_|_dragonborn_zhiyanzhe_', re.I)
DECOR = re.compile(
    r'decal|flag|lamp|stall|table|props?|curtain|sign|banner|carpet|shelf|rope|fruit|'
    r'food|goods|blanket|sugar|bread|spice|billboard|pavement|_vine_|_ground_|_fog_|_fence', re.I)


ffi = FFI()
ffi.cdef('void raster(int *, int, const double *, const int *, int);')
# A triangle clipped to four half-planes has at most seven vertices.

C_SOURCE = r'''
#ifdef _WIN32
int _fltused = 0;
#endif
static int floor(double x) { return (int)x - (x < (int)x); }
static int ceil(double x) { return (int)x + (x > (int)x); }
typedef struct { double p[3]; } Vertex;
static int clip(Vertex *src, int count, Vertex *dst, int axis, int bound, int direction) {
    int n = 0;
    for (int i = 0, j = count - 1; i < count; j = i++) {
        double a = src[j].p[axis] - bound, b = src[i].p[axis] - bound;
        if (a * b < 0) {
            double t = a / (a - b);
            for (int k = 0; k < 3; k++)
                dst[n].p[k] = src[j].p[k] + t * (src[i].p[k] - src[j].p[k]);
            n++;
        }
        if (b * direction >= 0) dst[n++] = src[i];
    }
    return n;
}
static void bounds(Vertex *v, int n, int axis, int size, int *lo, int *hi) {
    *lo = size;
    *hi = -1;
    for (int i = 0; i < n; i++) {
        int p = (int)floor(v[i].p[axis]);
        if (p < *lo) *lo = p;
        if (p > *hi) *hi = p;
    }
    if (*lo < 0) *lo = 0;
    if (*hi >= size) *hi = size - 1;
}
void raster(int *grid, int size, const double *v, const int *idx, int faces) {
    Vertex tri[3], scratch[8], strip[8], cell[8];
    for (int f = 0; f < faces; f++) {
        int top, bottom, left, right;
        for (int i = 0; i < 3; i++)
            for (int k = 0; k < 3; k++) tri[i].p[k] = v[3 * idx[f * 3 + i] + k];
        bounds(tri, 3, 1, size, &top, &bottom);
        for (int y = top; y <= bottom; y++) {
            int n = clip(tri, 3, scratch, 1, y, 1);
            n = clip(scratch, n, strip, 1, y + 1, -1);
            bounds(strip, n, 0, size, &left, &right);
            for (int x = left; x <= right; x++) {
                int m = clip(strip, n, scratch, 0, x, 1);
                m = clip(scratch, m, cell, 0, x + 1, -1);
                int *value = &grid[y * size + x];
                for (int i = 0; i < m; i++) {
                    int cm = (int)ceil(cell[i].p[2] * 100);
                    if (cm > *value) *value = cm;
                }
            }
        }
    }
}
'''


def compile_raster(tmp):
    source = Path(tmp) / 'raster.c'
    target = Path(tmp) / 'raster.dll'
    source.write_text(C_SOURCE, encoding='ascii')
    flags = (['-nostdlib', '-fuse-ld=lld', '-Wl,/noentry,/export:raster']
             if sys.platform == 'win32' else ['-fPIC'])
    subprocess.run(['clang', '-O3', '-fno-builtin', '-shared', *flags, str(source), '-o', str(target)], check=True)
    return ffi.dlopen(str(target))


def rasterize(lib, grid, vertices, indices):
    lib.raster(ffi.from_buffer('int[]', grid), len(grid), ffi.from_buffer('double[]', vertices),
               ffi.from_buffer('int[]', indices), len(indices))


def overhead_runs(lib, vertices, indices):
    # A single floatingisland mesh spans several widely separated islands.
    # Clip to pixels, preserving empty space and keeping different meshes separate.
    x, y = np.floor(vertices[:, :2].min(0)).astype(int)
    width, height = np.floor(vertices[:, :2].max(0)).astype(int) - (x, y) + 1
    if x < 0 or y < 0 or x + width > SIZE or y + height > SIZE:
        raise ValueError('Floating mesh outside canvas')
    size = max(width, height)
    empty = np.iinfo(np.int32).min
    upper = np.full((size, size), empty, dtype=np.int32)
    lower = np.full_like(upper, empty)
    local = vertices - (x, y, 0)
    rasterize(lib, upper, local, indices)
    local[:, 2] *= -1  # floor(min(z)) = -ceil(max(-z))
    rasterize(lib, lower, local, indices)
    for row in range(height):
        edges = np.flatnonzero(np.diff(np.r_[False, upper[row, :width] != empty, False]))
        for a, b in edges.reshape(-1, 2):
            limits = np.column_stack((-lower[row, a:b], upper[row, a:b]))
            yield [int(y + row), int(x + a), *limits.ravel().tolist()]


def instances(glb, transform):
    sx, ox, sz, oz = transform
    doc = glb.doc
    selected = {}
    for i, mesh in enumerate(doc['meshes']):
        for p in mesh['primitives']:
            names = mesh['name'] + ' ' + doc['materials'][p['material']]['name']
            if not FLOATING.search(mesh['name']) and (not SOLID.search(names) or DECOR.search(names)):
                continue
            v = glb.accessor(p['attributes']['POSITION']).astype(np.float64)
            idx = glb.accessor(p['indices']).reshape(-1, 3).astype(np.int32)
            if (p.get('mode', 4) != 4 or not np.isfinite(v).all()
                    or idx.min() < 0 or idx.max() >= len(v)):
                raise ValueError(names)
            selected.setdefault(i, []).append((v, idx))
    for index in doc['scenes'][doc.get('scene', 0)]['nodes']:
        node = doc['nodes'][index]
        if node.get('children'):
            raise ValueError('Expected flat world-space GLB scene')
        if node['mesh'] not in selected:
            continue
        matrix = np.array(node['matrix'], dtype=np.float64).reshape(4, 4).T
        if not np.isfinite(matrix).all():
            raise ValueError(node['name'])
        for v, idx in selected[node['mesh']]:
            world = v @ matrix[:3, :3].T + matrix[:3, 3]
            pixels = np.column_stack((ox - sx * world[:, 0], oz + sz * world[:, 2], world[:, 1]))
            yield pixels, idx, doc['meshes'][node['mesh']]['name']


def export(lib, source, output, map_id):
    filename, _, transform = MAPS[map_id]
    path = source / filename
    glb = Glb(path)
    empty = np.iinfo(np.int32).min
    grid = np.full((SIZE, SIZE), empty, dtype=np.int32)
    # A detached ruin high above every terrain cell in its footprint has a usable underpass.
    # Keep other buildings under that ruin in the ordinary raster.
    airborne = set()
    spans = set()
    terrain = OUTPUT.parent / 'terrain'
    meta = json.loads((terrain / (map_id + '.json')).read_text(encoding='utf8'))
    w, h = meta['width'], meta['height']
    ground = np.frombuffer(gzip.decompress((terrain / meta['dataFile']).read_bytes()), '<f4', w * h).reshape(h, w)
    sx, ox, sz, oz = transform
    faces = 0
    with glb.stream:
        for vertices, indices, name in instances(glb, transform):
            if FLOATING.search(name):
                spans.update(map(tuple, overhead_runs(lib, vertices, indices)))
                continue
            if (map_id == '100000' and RUIN.search(name)) or '_neutralfield_balloon_ride_' in name:
                x0, y0, base = vertices.min(axis=0)
                x1, y1, top = vertices.max(axis=0)
                col = ((np.array([x0, x1]) - ox) / sx - meta['originX']) / meta['cellMeters']
                row = ((np.array([y1, y0]) - oz) / sz - meta['originZ']) / meta['cellMeters']
                if col[0] >= 0 and col[1] < w-1 and row[0] >= 0 and row[1] < h-1:
                    local = ground[int(row[0]):int(row[1])+2, int(col[0]):int(col[1])+2]
                    if base - local.max() > 80:
                        if 'dragonbornruin' in name.lower():
                            airborne.add(tuple(round(float(v), 4) for v in (x0, y0, x1, y1, base, top)))
                        else:
                            spans.update(map(tuple, overhead_runs(lib, vertices, indices)))
                        continue
            rasterize(lib, grid, vertices, indices)
            faces += len(indices)
    runs = []
    for y, row in enumerate(grid):
        edges = np.flatnonzero(np.diff(np.r_[False, row != empty, False]))
        for a, b in edges.reshape(-1, 2):
            runs.append([y, int(a), *row[a:b].tolist()])
    if not runs:
        raise ValueError('No geometry in ' + filename)
    data = dict(format='azur-solid-obstacles-v3', mapId=map_id, canvas=SIZE,
                source=filename, sha256=sha256_file(path), triangles=faces, runs=runs,
                overhead=sorted(airborne), overheadRuns=sorted(spans))
    print(map_id, 'overhead:', len(airborne), 'boxes,', len(spans), 'runs')
    output.mkdir(parents=True, exist_ok=True)
    target = output / (map_id + '.json.gz')
    raw = json.dumps(data, separators=(',', ':')).encode()
    target.write_bytes(gzip.compress(raw, compresslevel=6, mtime=0))
    print(target, faces, 'triangles', np.count_nonzero(grid != empty), 'pixels', len(runs), 'runs')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('--output', type=Path, default=OUTPUT)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        library = compile_raster(tmp)
        try:
            for key in MAPS:
                export(library, args.source, args.output, key)
        finally:
            ffi.dlclose(library)
