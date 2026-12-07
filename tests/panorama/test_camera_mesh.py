"""Camera mesh regressions runnable with Composa's standalone Python runtime."""
from pathlib import Path
import sys
import unittest

import torch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "panorama"))
import standalone  # Sets up the same vendor path as the installed entry point.
from standalone_camera import _mesh


class CameraMeshTests(unittest.TestCase):
    def test_grazing_plane_preserves_all_triangles(self):
        height, width = 24, 40
        disparity = torch.linspace(.09, .8, width).expand(height, width)
        image = torch.zeros((height, width, 3))
        depth = disparity.reciprocal()
        self.assertGreater(float((depth[0, 0] - depth[0, 1]) / depth[0, 0]), .04)
        mesh = _mesh(depth, 35., image)
        self.assertEqual(mesh.faces.shape[0], 2 * (height - 1) * (width - 1))
        torch.testing.assert_close(-mesh.vertices[:, 2].reshape(depth.shape), depth)

    def test_blurred_silhouette_has_no_cross_layer_triangles(self):
        height, width = 24, 48
        x = torch.arange(width, dtype=torch.float32)
        depth = (0.5 - (x - 20).clamp(0, 7) / 28).reciprocal().expand(height, width)
        guide = torch.where(x < 25, .12, .8).expand(height, width)[..., None].expand(-1, -1, 3)
        mesh = _mesh(depth, 100., guide)
        z = -mesh.vertices[:, 2].reshape(height, width)
        torch.testing.assert_close(z[:, :25], torch.full_like(z[:, :25], 2))
        torch.testing.assert_close(z[:, 25:], torch.full_like(z[:, 25:], 4))
        self.assertEqual(mesh.faces.shape[0], 2 * (height - 1) * (width - 2))
        torch.testing.assert_close(z.flatten()[mesh.faces].diff(dim=1), torch.zeros_like(z.flatten()[mesh.faces[:, :2]]))


if __name__ == "__main__":
    torch.set_num_threads(4)
    unittest.main()
