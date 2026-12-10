# Generates Resources/Textures/StochasticBlueNoise.png: python -I "Tools~/bluenoise.py" <out.png>
# Void-and-cluster blue noise (Ulichney 1993), toroidal, N x N ranks -> 0..1. Two independent masks -> RG.
import sys, numpy as np
from PIL import Image
N = 64; SIGMA = 1.9
def kernel():
    d = np.minimum(np.arange(N), N - np.arange(N)).astype(float)
    return np.exp(-(d[:, None]**2 + d[None, :]**2) / (2 * SIGMA**2))
K = kernel(); KF = np.fft.fft2(K)
def energy(b): return np.real(np.fft.ifft2(np.fft.fft2(b.astype(float)) * KF))
def add(E, y, x, s): E += s * np.roll(np.roll(K, y, 0), x, 1)
def mask(seed):
    rng = np.random.default_rng(seed)
    n0 = N * N // 10
    b = np.zeros((N, N), bool); b.flat[rng.choice(N * N, n0, replace=False)] = True
    E = energy(b)
    while True:  # relax the initial pattern: move tightest cluster to largest void
        c = np.argmax(np.where(b, E, -np.inf)); b.flat[c] = False; add(E, *divmod(c, N), -1)
        v = np.argmin(np.where(b, np.inf, E))
        if v == c: b.flat[c] = True; add(E, *divmod(c, N), 1); break
        b.flat[v] = True; add(E, *divmod(v, N), 1)
    rank = np.zeros((N, N), int); proto = b.copy(); Ep = E.copy()
    for r in range(n0 - 1, -1, -1):  # phase 1: remove clusters
        c = np.argmax(np.where(proto, Ep, -np.inf)); proto.flat[c] = False; add(Ep, *divmod(c, N), -1); rank.flat[c] = r
    for r in range(n0, N * N):        # phases 2-3: fill voids
        v = np.argmin(np.where(b, np.inf, E)); b.flat[v] = True; add(E, *divmod(v, N), 1); rank.flat[v] = r
    return (rank + 0.5) / (N * N)
r, g = mask(1), mask(2)
img = np.zeros((N, N, 3), np.uint8); img[..., 0] = np.floor(r * 256).clip(0, 255); img[..., 1] = np.floor(g * 256).clip(0, 255)
Image.fromarray(img).save(sys.argv[1])
# check: spectrum low frequencies should be near empty
f = np.abs(np.fft.fftshift(np.fft.fft2(r - r.mean())))
c = N // 2; print("low-freq energy ratio", round(f[c-3:c+4, c-3:c+4].mean() / f.mean(), 3), "hist", np.histogram(img[..., 0], 4, (0, 256))[0])
