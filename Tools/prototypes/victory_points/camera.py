"""HOI4's map camera as a pinhole (hoi4-recorder's camera_probe: it stands BACK map px south of the point it looks
at, FOV vertical): map points (x, y up, z north) to screen pixels."""
import numpy as np


class Cam:
    def __init__(self, look_x, look_z, height, screen=(2560, 1440), fov=0.785, back=30.0, ground=9.5):
        self.pos = np.array([look_x, height, look_z - back])
        look = np.array([look_x, ground, look_z])
        f = look - self.pos
        self.fwd = f / np.linalg.norm(f)
        self.right = np.array([1.0, 0.0, 0.0])
        self.up = np.cross(self.fwd, self.right) * -1
        if self.up[1] < 0:
            self.up = -self.up
        self.w, self.h = screen
        self.focal = (self.h / 2) / np.tan(fov / 2)

    def project(self, x, y, z):
        """Screen (px from the top left) of map point (x, y, z), and its depth; None behind the camera."""
        d = np.array([x, y, z]) - self.pos
        depth = d @ self.fwd
        if depth <= 0:
            return None
        sx = self.w / 2 + self.focal * (d @ self.right) / depth
        sy = self.h / 2 - self.focal * (d @ self.up) / depth
        return sx, sy, depth

    def ground(self, sx, sy, y=9.5):
        """The map point (x, z) under screen pixels (arrays), on the plane at height y."""
        rx = (sx - self.w / 2) / self.focal
        ry = -(sy - self.h / 2) / self.focal
        ray = self.fwd[None, None, :] + rx[..., None] * self.right + ry[..., None] * self.up
        t = (y - self.pos[1]) / ray[..., 1]
        return self.pos[0] + t * ray[..., 0], self.pos[2] + t * ray[..., 2]
