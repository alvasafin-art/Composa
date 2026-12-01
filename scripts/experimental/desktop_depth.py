"""DVC3 worker shipped with the local Composa depth experiment."""

from importlib import import_module
from pathlib import Path
import sys


bundle = Path(__file__).resolve().parent
sys.path[:0] = [str(bundle), str(bundle / 'packages')]
continuation = import_module('continue')


def refine(job):
    c = continuation
    c.cv2.setNumThreads(6)
    c.WRITE_DIAGNOSTICS = False
    w, h, primary, optical = c.read_coverage(job / 'depth16.dcov')
    with c.Image.open(job / 'original.png') as image:
        rgb = c.np.asarray(image.convert('RGB'), c.np.float32) / 255
    matte = c.np.fromfile(job / 'alpha.raw', c.np.uint8).reshape(h, w) / c.np.float32(255)
    norm, metric, valid, ratio = c.nearest_camera(job / 'shared.map', w, h)
    c.make_candidate(None, job, 'auto', matte, primary, optical, c.decode(rgb), rgb,
                     norm, metric, valid, ratio, tiers=('guard',))
    (job / 'rgb-auto-guard.dcov').replace(job / 'refined.dcov')


if __name__ == '__main__':
    refine(Path(sys.argv[1]))
