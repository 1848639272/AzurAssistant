import base64
import gzip
import json
from pathlib import Path
import tempfile
import unittest

from PIL import Image
from import_map_assets import run


class ImportTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent)
        self.addCleanup(temp.cleanup)
        self.src = Path(temp.name) / 'maps'
        self.app = self.src.parent / 'app'
        self.dest = self.app / 'assets/map'
        self.app.mkdir()
        for folder in ('poi/icons', 'tiles/fls', 'native'):
            (self.src / folder).mkdir(parents=True)
        Image.new('RGB', (256, 256)).save(self.src / 'tiles/fls/-16_15.png')
        Image.new('RGB', (32, 32)).save(self.src / 'poi/icons/check.png')

    def test_import(self):
        Image.new('RGB', (2048, 2048)).save(self.src / 'native/tex_minimap_200000.webp')
        Image.new('RGB', (64, 64)).save(self.src / 'fls-overview.jpg')
        payload = base64.b64encode(gzip.compress(b'{"points":[]}')).decode()
        (self.src / 'poi/tc-101000.js').write_text(f'receive("tc-101000","{payload}")')
        run(self.src, self.app)
        self.assertFalse(self.dest.exists())
        run(self.src, self.app, apply=True)
        self.assertEqual(json.loads((self.dest / 'poi/tc-101000.json').read_bytes()), {'points': []})
        for name in ('icons/check.png', 'tiles/fls/-16_15.png', 'xll.png', 'fls-overview.jpg'):
            with Image.open(self.dest / name) as image:
                image.verify()

    def test_conflict(self):
        icon = self.dest / 'icons/check.png'
        icon.parent.mkdir(parents=True)
        icon.write_bytes(b'old')
        with self.assertRaises(FileExistsError):
            run(self.src, self.app, apply=True)
        self.assertFalse((self.dest / 'tiles').exists())
        self.assertEqual(icon.read_bytes(), b'old')
        run(self.src, self.app, apply=True, overwrite=True)
        self.assertEqual(icon.read_bytes(), (self.src / 'poi/icons/check.png').read_bytes())

    def test_overview(self):
        from unittest.mock import patch
        from import_map_assets import plan
        import io
        folder = self.src / 'tiles/fls'
        original = Path.iterdir
        read = Path.read_bytes
        png = (folder / '-16_15.png').read_bytes()

        def listing(path):
            if path == folder:
                return (folder / f'{x}_{y}.png' for x in range(-16, 16) for y in range(-16, 16))
            return original(path)

        with patch.object(Path, 'iterdir', listing), patch.object(Path, 'read_bytes', lambda p: png if p.parent == folder else read(p)):
            # Give all virtual coordinates the same validated source metadata.
            stat_fn = Path.stat
            with patch.object(Path, 'stat', lambda p, **kw: stat_fn(folder / '-16_15.png' if p.parent == folder else p, **kw)):
                result = plan(self.src)
        with Image.open(io.BytesIO(result['fls-overview.jpg'])) as image:
            self.assertEqual(image.size, (2048, 2048))

    def test_paths(self):
        for source in (self.src / '..' / 'maps', self.app):
            with self.assertRaises(ValueError):
                run(source, self.app, apply=True)
        (self.src / 'tiles/fls/16_0.png').write_bytes(b'bad')
        with self.assertRaisesRegex(ValueError, 'coordinates'):
            run(self.src, self.app, apply=True)
        self.assertFalse(self.dest.exists())


if __name__ == '__main__':
    unittest.main()
