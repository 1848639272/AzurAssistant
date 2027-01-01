"""Validate a local maps directory and optionally import selected assets."""
import argparse
import base64
import gzip
import io
import json
import os
from pathlib import Path, PureWindowsPath
import re
import stat
import tempfile
import zlib

from PIL import Image

LIMIT = 128 * 1024 * 1024


def check(path, directory=False):
    """Check ancestors before touching descendants, including Windows junctions."""
    for part in (*reversed(path.parents), path):
        try:
            info = part.lstat()
        except FileNotFoundError:
            return False
        if stat.S_ISLNK(info.st_mode) or getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f'Linked path: {part}')
        if directory or part != path:
            if not stat.S_ISDIR(info.st_mode):
                raise ValueError(f'Expected directory: {part}')
        elif not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
            raise ValueError(f'Expected unlinked regular file: {part}')
    return True


def root(value):
    path = Path(value)
    if not path.is_absolute() or str(path).startswith(('\\\\', '//')) or '..' in path.parts:
        raise ValueError('Use absolute local paths without ..')
    if any(':' in s or s.endswith((' ', '.')) for s in path.parts[1:]) or not check(path, True):
        raise ValueError(f'Invalid directory: {path}')
    return path.resolve(strict=True)


def points(path, data):
    if path.suffix == '.js':
        text = data.decode('utf-8-sig')
        start = text.index('receive(') + len('receive(')
        key, payload = json.loads('[' + text[start:text.index(')', start)] + ']')
        if key != path.stem or not isinstance(payload, str):
            raise ValueError(f'Invalid point envelope: {path}')
        with gzip.GzipFile(fileobj=io.BytesIO(base64.b64decode(payload, validate=True))) as stream:
            data = stream.read(LIMIT + 1)
    if len(data) > LIMIT:
        raise ValueError(f'Oversized point data: {path}')
    doc = json.loads(data.decode('utf-8-sig'))
    if not isinstance(doc, dict) or not isinstance(doc.get('points'), list):
        raise ValueError(f'Missing points array: {path}')
    return json.dumps(doc, ensure_ascii=False, allow_nan=False, separators=(',', ':')).encode()


def encode(image, fmt):
    buf = io.BytesIO()
    image.save(buf, fmt, quality=92)
    return buf.getvalue()


def plan(source):
    files = {}
    names = set()

    def add(name, data):
        if name.casefold() in names:
            raise ValueError(f'Ambiguous input: {name}')
        names.add(name.casefold())
        files[name] = data

    def read(path):
        if not check(path) or path.stat().st_size > LIMIT:
            raise ValueError(f'Missing or oversized file: {path}')
        return path.read_bytes()

    def picture(path, name, size=None):
        data = read(path)
        fmt = {'.png': 'PNG', '.jpg': 'JPEG', '.webp': 'WEBP'}[path.suffix.lower()]
        with Image.open(io.BytesIO(data), formats=[fmt]) as im:
            if im.width != im.height and size != 'icon' or max(im.size) > (2048 if size == 'icon' else 8192):
                raise ValueError(f'Invalid image dimensions: {path}')
            if isinstance(size, int) and im.size != (size, size):
                raise ValueError(f'Expected {size}x{size}: {path}')
            im.load()
            add(name, encode(im, 'PNG') if fmt == 'WEBP' else data)
            if size == 256:
                return im.convert('RGB').resize((64, 64), Image.Resampling.LANCZOS)

    for region in ('xysg', 'fls'):
        name = region + '-overview.jpg'
        if check(source / name):
            picture(source / name, name)
        folder = source / 'tiles' / region
        if not check(folder, True):
            continue
        overview = Image.new('RGB', (2048, 2048))
        count = 0
        for path in sorted(folder.iterdir()):
            if path.suffix.lower() != '.png':
                continue
            if not re.fullmatch(r'-?[0-9]{1,2}_-?[0-9]{1,2}\.png', path.name):
                raise ValueError(f'Invalid tile: {path}')
            x, y = map(int, path.stem.split('_'))
            if not (-16 <= x <= 15 and -16 <= y <= 15) or path.stem != f'{x}_{y}':
                raise ValueError(f'Invalid tile coordinates: {path}')
            tile = picture(path, f'tiles/{region}/{path.name}', 256)
            overview.paste(tile, ((x + 16) * 64, (y + 16) * 64))
            count += 1
        if name not in files and count == 1024:
            add(name, encode(overview, 'JPEG'))
        elif name not in files and count:
            print(f'{region}: {count}/1024 tiles, no overview generated')

    for name in ('xll.png', 'native/tex_minimap_200000.webp'):
        if check(source / name):
            picture(source / name, 'xll.png', 2048)
    for region in ('100000', '101000', '200000'):
        for ext in ('json', 'js'):
            path = source / 'poi' / f'tc-{region}.{ext}'
            if check(path):
                add(f'poi/tc-{region}.json', points(path, read(path)))
    for folder in (source / 'poi/icons', source / 'icons'):
        if check(folder, True):
            for path in sorted(folder.iterdir()):
                if path.suffix.lower() != '.png':
                    continue
                if not re.fullmatch(r'[a-zA-Z0-9_-]{1,128}\.png', path.name) or PureWindowsPath(path.name).is_reserved():
                    raise ValueError(f'Invalid icon name: {path}')
                picture(path, 'icons/' + path.name, 'icon')
    if not files:
        raise ValueError('No supported files found in source directory')
    return files


def run(source, app, apply=False, overwrite=False):
    source, dest = root(source), root(app) / 'assets/map'
    check(dest, True)
    if source.is_relative_to(dest) or dest.is_relative_to(source):
        raise ValueError('Source and destination overlap')
    files = plan(source)
    existing = [name for name in files if check(dest / name)]
    print(f'{dest}: {len(files)} files, {len(existing)} existing')
    if existing and not overwrite:
        raise FileExistsError(f'Conflict: {existing[0]} (use --overwrite to replace)')
    if not apply:
        print('Validation only. No files written.')
        return
    for name, data in files.items():
        path = dest / name
        check(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        check(path.parent, True)
        temp = tempfile.NamedTemporaryFile(dir=path.parent, delete=False)
        tmp = Path(temp.name)
        try:
            with temp:
                temp.write(data)
            if overwrite or os.name == 'nt':
                # Windows rename fails if the destination already exists.
                (os.replace if overwrite else os.rename)(tmp, path)
            else:
                os.link(tmp, path)
        finally:
            tmp.unlink(missing_ok=True)
    print('Import complete.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--source', required=True, type=Path)
    parser.add_argument('--app', required=True, type=Path)
    parser.add_argument('--apply', action='store_true')
    parser.add_argument('--overwrite', action='store_true')
    try:
        run(**vars(parser.parse_args()))
    except (OSError, ValueError, EOFError, zlib.error, Image.DecompressionBombError) as exc:
        parser.error(str(exc))
