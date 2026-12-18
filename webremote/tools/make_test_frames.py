#!/usr/bin/env python3
"""Generate DevHost test-pattern frames as JPEG without PIL: write 24-bit BMPs, convert with macOS `sips`.
Usage: python3 tools/make_test_frames.py  (writes src/DevHost/frames/{a,b}NN.jpg)"""
import os, struct, subprocess, sys, tempfile

W, H = 1280, 720
OUT = os.path.join(os.path.dirname(__file__), '..', 'src', 'DevHost', 'frames')
SEG = {'0': 'abcdef', '1': 'bc', '2': 'abged', '3': 'abgcd', '4': 'fgbc', '5': 'afgcd', '6': 'afgedc', '7': 'abc', '8': 'abcdefg', '9': 'abfgcd'}

def new(): return [bytearray(W * 3) for _ in range(H)]
def rect(img, x0, y0, x1, y1, c):
    x0, y0, x1, y1 = max(0, x0), max(0, y0), min(W, x1), min(H, y1)
    if x0 >= x1: return
    row = bytes((c[2], c[1], c[0])) * (x1 - x0)
    for y in range(y0, y1): img[y][x0 * 3:x1 * 3] = row
def digit(img, x, y, ch, s, c):
    t = s // 5
    segs = {'a': (x, y, x + s, y + t), 'b': (x + s - t, y, x + s, y + s), 'c': (x + s - t, y + s, x + s, y + 2 * s),
            'd': (x, y + 2 * s - t, x + s, y + 2 * s), 'e': (x, y + s, x + t, y + 2 * s), 'f': (x, y, x + t, y + s),
            'g': (x, y + s - t // 2, x + s, y + s + t // 2)}
    for k in SEG[ch]: rect(img, *segs[k], c)
def save(img, path):
    pad = (4 - (W * 3) % 4) % 4
    data = b''.join(bytes(img[y]) + b'\0' * pad for y in range(H - 1, -1, -1))
    hdr = b'BM' + struct.pack('<IHHI', 54 + len(data), 0, 0, 54) + struct.pack('<IiiHHIIiiII', 40, W, H, 1, 24, 0, len(data), 2835, 2835, 0, 0)
    with tempfile.NamedTemporaryFile(suffix='.bmp', delete=False) as f: f.write(hdr + data); tmp = f.name
    subprocess.run(['sips', '-s', 'format', 'jpeg', '-s', 'formatOptions', '70', tmp, '--out', path], check=True, capture_output=True)
    os.unlink(tmp)

def frame(set_, i, n):
    img = new()
    bars = [(192,192,192),(192,192,0),(0,192,192),(0,192,0),(192,0,192),(192,0,0),(0,0,192)] if set_ == 'a' else \
           [(30,60,110),(40,80,140),(50,100,170),(60,120,200),(70,140,230),(80,160,250),(90,180,255)]
    bw = W // len(bars)
    for k, c in enumerate(bars): rect(img, k * bw, 0, (k + 1) * bw, H * 2 // 3, c)
    rect(img, 0, H * 2 // 3, W, H, (20, 20, 24))
    # moving box
    x = int((W - 160) * i / max(1, n - 1)); rect(img, x, H * 2 // 3 + 20, x + 160, H - 20, (255, 140, 0))
    # grid crosshair in the middle to check absolute-click alignment
    rect(img, W // 2 - 1, 0, W // 2 + 1, H, (255, 255, 255)); rect(img, 0, H // 2 - 1, W, H // 2 + 1, (255, 255, 255))
    # frame number
    s = f'{i:02d}'; rect(img, 40, 40, 40 + 2 * 110 + 20, 40 + 200 + 20, (0, 0, 0))
    for k, ch in enumerate(s): digit(img, 50 + k * 110, 50, ch, 90, (255, 255, 255))
    # monitor label: A=1 B=2
    rect(img, W - 140, 40, W - 40, 260, (0, 0, 0)); digit(img, W - 130, 50, '1' if set_ == 'a' else '2', 80, (0, 255, 120))
    return img

os.makedirs(OUT, exist_ok=True)
for set_, n in (('a', 20), ('b', 6)):
    for i in range(n):
        save(frame(set_, i, n), os.path.join(OUT, f'{set_}{i:02d}.jpg'))
print('ok', sorted(os.listdir(OUT)))
