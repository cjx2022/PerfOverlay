#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""从 docs/logo.png 生成 MSIX/商店所需的四种图标（纯本地，无网络）。

用法： "E:/python/python.exe" _msix/make-icons.py
（py 启动器会选中另一个无 PIL 的解释器，必须写全路径）

产物（_msix/Assets/）：
  StoreLogo.png           50x50    MSIX 包清单必需
  Square44x44Logo.png     44x44    MSIX 包清单必需
  Square150x150Logo.png   150x150  MSIX 包清单必需
  Wide310x150Logo.png     310x150  MSIX 包清单必需

商店另需 300x300 应用磁贴图标（见 STORE-README.md），也在这里一并生成：
  StoreTile300.png        300x300
"""

import os
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
SRC = os.path.join(ROOT, "docs", "logo.png")
OUT = os.path.join(HERE, "Assets")


def cover(size, src, path):
    """等比缩放并居中裁切成目标尺寸，不留黑边。"""
    canvas = Image.new("RGBA", size, (0, 0, 0, 0))
    sw, sh = src.size
    scale = max(size[0] / sw, size[1] / sh)
    nw, nh = round(sw * scale), round(sh * scale)
    tmp = src.resize((nw, nh), Image.LANCZOS)
    left = (size[0] - nw) // 2
    top = (size[1] - nh) // 2
    canvas.alpha_composite(tmp, (left, top))
    canvas.convert("RGB").save(path, "PNG")


def main():
    if not os.path.isfile(SRC):
        raise SystemExit("找不到源图: " + SRC)
    os.makedirs(OUT, exist_ok=True)
    src = Image.open(SRC).convert("RGBA")
    print("源图: %s (%dx%d)" % (SRC, src.width, src.height))

    targets = [
        ("StoreLogo.png", (50, 50)),
        ("Square44x44Logo.png", (44, 44)),
        ("Square150x150Logo.png", (150, 150)),
        ("Wide310x150Logo.png", (310, 150)),
        ("StoreTile300.png", (300, 300)),
    ]
    for name, size in targets:
        p = os.path.join(OUT, name)
        cover(size, src, p)
        print("  %-24s %dx%d  %d B" % (name, size[0], size[1], os.path.getsize(p)))


if __name__ == "__main__":
    main()
