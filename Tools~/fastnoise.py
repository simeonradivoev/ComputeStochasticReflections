# Generates Resources/Textures/StochasticFilterAdaptedNoise.png:
#   python -I "Tools~/fastnoise.py" <out.png> 2000000 reflections   (numba, a few minutes; "gi" for the GI's Gaussian)
# "reflections": the filter is CSResolve's ray reuse (the 8 kOffsets, averaged over their 4 per-pixel turns, in ray texels)
# followed by CSTemporal's blend (history kept ~0.95 per frame). Only RG (the disk point) is used by the reflections.
# Filter-adapted spatiotemporal noise (after Donnelly et al. 2024, "FAST"): a 64x64x32 toroidal volume whose values are
# swapped until the noise left after our filters (spatial Gaussian sigma 1.9, temporal EMA alpha 0.1) is minimal.
#   RG: cosine-hemisphere direction as a unit-disk point (x, y) mapped to [0, 1] (vector loss: the filtered vectors -> 0)
#   B : scalar, ray step jitter
#   A : scalar, ray-reuse pattern rotation
# Output: a 64 x (64*32) RGBA8 PNG flipbook, slice s at rows [64 s, 64 s + 64).
import sys, numpy as np
from numba import njit
from PIL import Image

W, H, T = 64, 64, 32
SIGMA, ALPHA = 1.9, 0.1
REFL_ALPHA = 0.06   # CSTemporal: the history is kept 0.85-0.96 per frame
LAMBDA = 0.05   # weight of the per-pixel temporal term (else the optimiser makes pixels constant in time)

REUSE = [(0, 0), (0, 2), (2, -2), (-2, -2), (2, 1), (-2, 1), (1, -1), (-1, 3)]   # CSResolve kOffsets (x, y)

def reuse_kernel():
    # the 8 reused rays, equally weighted, averaged over the four 90-degree turns a pixel may have
    k = np.zeros((H, W))
    for ox, oy in REUSE:
        for rx, ry in ((ox, oy), (-oy, ox), (-ox, -oy), (oy, -ox)):
            k[ry % H, rx % W] += 1.0
    return k / k.sum()

def autocorr(kind, alpha):
    # F = spatial(x, y) * ema(t), toroidal; G = F (*) F reversed, via FFT
    if kind == 'gi':
        xs = np.minimum(np.arange(W), W - np.arange(W)).astype(float)
        g = np.exp(-xs**2 / (2 * SIGMA**2))
        gs = np.outer(g, g); gs /= gs.sum()
    else:
        gs = reuse_kernel()
    ft = alpha * (1 - alpha) ** np.arange(T); ft /= ft.sum()
    Fv = gs[None, :, :] * ft[:, None, None]
    Ff = np.fft.fftn(Fv)
    G = np.real(np.fft.ifftn(Ff * np.conj(Ff)))         # G[t, y, x], symmetric
    ftf = np.fft.fft(ft)
    Gt = np.real(np.fft.ifft(ftf * np.conj(ftf)))       # EMA alone, per pixel
    G[:, 0, 0] += LAMBDA * Gt
    return G

@njit(cache=True)
def optimise(x, G, R, iters, seed):
    # x: (T, H, W, C); G: (T, H, W); swaps change E = sum |F*x|^2 by 2 d.(y_a - y_b) + |d|^2 (2 G0 - 2 G(a-b))
    np.random.seed(seed)
    T_, H_, W_, C = x.shape
    # y = G * x (toroidal), direct
    y = np.zeros_like(x)
    for t in range(T_):
        for j in range(H_):
            for i in range(W_):
                for dt in range(T_):
                    for dj in range(-R, R + 1):
                        for di in range(-R, R + 1):
                            gv = G[dt, dj % H_, di % W_]
                            for c in range(C):
                                y[t, j, i, c] += gv * x[(t - dt) % T_, (j - dj) % H_, (i - di) % W_, c]
    G0 = G[0, 0, 0]
    acc = 0
    for it in range(iters):
        ta = np.random.randint(T_); ja = np.random.randint(H_); ia = np.random.randint(W_)
        tb = np.random.randint(T_); jb = ja; ib = ia                     # same pixel: its 32 values stay stratified
        if tb == ta: continue
        dot = 0.0; dd = 0.0
        for c in range(C):
            d = x[tb, jb, ib, c] - x[ta, ja, ia, c]
            dot += d * (y[ta, ja, ia, c] - y[tb, jb, ib, c])
            dd += d * d
        oj = (ja - jb) % H_; oi = (ia - ib) % W_
        gab = 0.0
        if min(oj, H_ - oj) <= R and min(oi, W_ - oi) <= R:
            gab = G[(ta - tb) % T_, oj, oi]
        dE = 2.0 * dot + dd * (2.0 * G0 - 2.0 * gab)
        if dE >= 0.0:
            continue
        acc += 1
        for c in range(C):
            d = x[tb, jb, ib, c] - x[ta, ja, ia, c]
            x[ta, ja, ia, c] += d
            x[tb, jb, ib, c] -= d
            # y += d * (G(. - a) - G(. - b))
            for dt in range(T_):
                for dj in range(-R, R + 1):
                    for di in range(-R, R + 1):
                        gv = G[dt, dj % H_, di % W_]
                        y[(ta + dt) % T_, (ja + dj) % H_, (ia + di) % W_, c] += d * gv
                        y[(tb + dt) % T_, (jb + dj) % H_, (ib + di) % W_, c] -= d * gv
    return acc

def energy_spectrum(x):
    # low-frequency share of the spatial spectrum of one slice and of the temporal spectrum per pixel
    s = x[0, :, :, 0] - x[0, :, :, 0].mean()
    P = np.abs(np.fft.fft2(s))**2
    fy = np.fft.fftfreq(H)[:, None]; fx = np.fft.fftfreq(W)[None, :]
    low = (np.sqrt(fx**2 + fy**2) < 0.125)
    sp = P[low].sum() / P.sum()
    tq = x[:, :, :, 0] - x[:, :, :, 0].mean(axis=0)
    Pt = (np.abs(np.fft.fft(tq, axis=0))**2).mean(axis=(1, 2))
    tl = Pt[1:4].sum() / Pt[1:].sum()
    return sp, tl

def main(out, iters, kind):
    G = autocorr(kind, ALPHA if kind == 'gi' else REFL_ALPHA)
    R = 6
    G[:, R + 1:H - R, :] = 0; G[:, :, R + 1:W - R] = 0
    N = W * H * T
    rng = np.random.default_rng(7)
    # vector: stratified unit-disk points (sqrt radius, R2 angle), shuffled
    # each pixel: 32 stratified disk points (Fibonacci spiral, sqrt radius) turned by a random angle, in random order
    k = np.arange(T)
    r = np.sqrt((k + 0.5) / T); ph = k * 2.3999632
    vec = np.zeros((T, H, W, 2))
    for j in range(H):
        for i in range(W):
            a = rng.random() * 2 * np.pi
            p = rng.permutation(T)
            vec[:, j, i, 0] = (r * np.cos(ph + a))[p]; vec[:, j, i, 1] = (r * np.sin(ph + a))[p]
    sc = []
    for _ in range(2):
        v = np.zeros((T, H, W, 1))
        for j in range(H):
            for i in range(W):
                v[:, j, i, 0] = ((k + rng.random()) / T - 0.5)[rng.permutation(T)]
        sc.append(v)
    print('before  vec', energy_spectrum(vec), 'scalar', energy_spectrum(sc[0]), flush=True)
    a = optimise(vec, G, R, iters, 1); print('vec accepted', a, energy_spectrum(vec), flush=True)
    for k in range(2 if kind == 'gi' else 0):
        a = optimise(sc[k], G, R, iters, 2 + k); print('scalar', k, 'accepted', a, energy_spectrum(sc[k]), flush=True)
    rgba = np.concatenate([(vec + 1) * 0.5, sc[0] + 0.5, sc[1] + 0.5], -1)   # (T, H, W, 4) in [0, 1]
    img = np.clip(np.round(rgba * 255), 0, 255).astype(np.uint8).reshape(T * H, W, 4)
    Image.fromarray(img, 'RGBA').save(out)
    print('saved', out)

if __name__ == '__main__':
    main(sys.argv[1], int(sys.argv[2]), sys.argv[3] if len(sys.argv) > 3 else 'reflections')
