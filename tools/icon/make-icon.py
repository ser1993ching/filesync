"""FileSync 应用图标的生成器。

设计要点（全部来自本项目的真实特点，不是通用「同步」图标）：

1. **两个一模一样的文件夹** —— 产品把 A / B 两端当作「地位对等」的两端
   （README 首句）。所以两端**完全相同**（同样大小、同样形状、标签都在左上），
   刻意**不做镜像**：镜像会读成「主目录 → 副目录」，与「对等」相悖。
2. **中间两条反向箭头** —— 默认策略是 TwoWay 对等双向同步；KeepBoth 意味着
   两个方向都要真正走一遍数据（不是单向复制）。
3. **箭头画在文件夹之下** —— 箭杆从文件夹背后探出、箭头抵住对面文件夹，
   读起来就是「数据在两端之间来回搬运」。
4. **扁平纯几何、无渐变** —— 与 UI 的零框架 GDI 自绘风格一致；
   配色取自 UI 自身的常量（面板灰 #F7F7F7 / 强调橙 #D77800）。

输出：
  - filesync.svg        矢量源文件（人工可编辑）
  - filesync.ico        多尺寸 Windows 图标（16/20/24/32/40/48/64/128/256）
  - filesync-<n>.png    各尺寸 PNG 预览

关于 .ico 里的格式：**小尺寸用 BMP、256 用 PNG**。
- PNG 压缩体积小（128/256 用 PNG，整个 .ico 约 55 KB）；
- BMP 是**未压缩的像素**，测试侧可以纯托管解析（读 BITMAPINFOHEADER + BGRA），
  直接断言「图标里真的有那个强调橙 #D77800」—— 不用引 PNG 解码库、也不用跨进程读 GDI。
所以这里自己拼 .ico 容器（PIL 只能整份同格式）。

用法：python make-icon.py <输出目录>
依赖：Pillow（开发期工具，不参与 .NET 构建门禁）
"""

from __future__ import annotations

import io
import struct
import sys
from pathlib import Path

from PIL import Image, ImageDraw

# ---------------------------------------------------------------- 配色
# 取自 src/FileSync.Ui/Win32Window.cs 的 UI 常量，保持品牌一致。
BADGE = (35, 38, 46, 255)        # 深石墨：任务栏浅色/深色底上都稳
FOLDER = (233, 236, 241, 255)     # 近白：与 UI 的「面板灰 #F7F7F7」同族
ACCENT = (215, 120, 0, 255)       # UI 强调色 #D77800（同步箭头）

SS = 8  # 超采样倍数：小尺寸边缘靠它做抗锯齿
CANVAS = 256.0

# ---------------------------------------------------------------- 几何（设计坐标 0..256）

BADGE_RECT = (8, 8, 248, 248)
BADGE_RADIUS = 56

# 两个文件夹：**完全相同**（标签都在左上），体现「地位对等」
FOLDER_L = (26, 70, 94, 190)
FOLDER_R = (162, 70, 230, 190)
TAB_W, TAB_H = 36, 24
FOLDER_RADIUS = 13

# 中间的双向箭头：跨度故意大于两文件夹之间的空档，好让箭杆藏进文件夹背后
ARROW_SPAN = (80, 176)
ARROW_Y_TOP = 108
ARROW_Y_BOTTOM = 152
ARROW_SHAFT = 15
ARROW_HEAD_LEN = 28
ARROW_HEAD_W = 30


def _s(v: float, size: int) -> float:
    """设计坐标 -> 目标像素坐标。"""
    return v * size / CANVAS


# ---------------------------------------------------------------- 图元


def draw_badge(d: ImageDraw.ImageDraw, size: int) -> None:
    """圆角方形徽章（Windows 11 风格）。"""
    m = _s(BADGE_RECT[0], size)
    d.rounded_rectangle(
        (m, m, size - m, size - m),
        radius=_s(BADGE_RADIUS, size),
        fill=BADGE,
    )


def draw_folder(
    d: ImageDraw.ImageDraw,
    size: int,
    x0: float,
    y0: float,
    x1: float,
    y1: float,
    tab_w: float,
    tab_h: float,
    radius: float,
    fill,
) -> None:
    """经典文件夹剪影：左上角一个小标签 + 下方主体。

    标签画成「向下多伸一截」的圆角矩形盖在主体左上角上，
    两个同色矩形取并集 => 标签与主体之间形成一个直角凹口，正是文件夹的标志性形状。
    """
    ax, ay = _s(x0, size), _s(y0, size)
    bx, by = _s(x1, size), _s(y1, size)
    tw, th = _s(tab_w, size), _s(tab_h, size)
    r = _s(radius, size)

    d.rounded_rectangle((ax, ay, ax + tw, ay + th * 2.2), radius=r, fill=fill)
    d.rounded_rectangle((ax, ay + th, bx, by), radius=r, fill=fill)


def draw_arrow(
    d: ImageDraw.ImageDraw,
    size: int,
    x_tail: float,
    x_tip: float,
    ymid: float,
    shaft: float,
    head_len: float,
    head_w: float,
    fill,
) -> None:
    """一条水平箭头。

    箭杆从尾部一直画到箭头根部，箭头是一个等腰三角形 —— 两者边缘重合，
    不会出现「圆头从三角形里戳出来」的怪形状。
    """
    tx, px = _s(x_tail, size), _s(x_tip, size)
    ym = _s(ymid, size)
    sh = _s(shaft, size)
    hl = _s(head_len, size)
    hw = _s(head_w, size)

    right = px > tx
    base = px - hl if right else px + hl

    d.rectangle((min(tx, base), ym - sh / 2, max(tx, base), ym + sh / 2), fill=fill)

    if right:
        d.polygon([(px, ym), (base, ym - hw / 2), (base, ym + hw / 2)], fill=fill)
    else:
        d.polygon([(px, ym), (base, ym - hw / 2), (base, ym + hw / 2)], fill=fill)


# ---------------------------------------------------------------- 渲染


def render(size: int) -> Image.Image:
    """在目标像素尺寸上渲染图标（内部按 SS 倍超采样后缩回）。"""
    big = size * SS
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    draw_badge(d, big)

    # 顺序要紧：**先画箭头，再画文件夹** ——
    # 这样箭杆被文件夹盖住，读起来是「数据从一端流到另一端」而不是「橙色戳在白块上」。
    draw_arrow(d, big, ARROW_SPAN[0], ARROW_SPAN[1], ARROW_Y_TOP,
               shaft=ARROW_SHAFT, head_len=ARROW_HEAD_LEN, head_w=ARROW_HEAD_W, fill=ACCENT)
    draw_arrow(d, big, ARROW_SPAN[1], ARROW_SPAN[0], ARROW_Y_BOTTOM,
               shaft=ARROW_SHAFT, head_len=ARROW_HEAD_LEN, head_w=ARROW_HEAD_W, fill=ACCENT)

    for f in (FOLDER_L, FOLDER_R):
        draw_folder(d, big, *f, TAB_W, TAB_H, FOLDER_RADIUS, FOLDER)

    return img.resize((size, size), Image.LANCZOS)


# ---------------------------------------------------------------- SVG


def svg_folder(x0: float, y0: float, x1: float, y1: float) -> str:
    """与 PIL 绘制**严格同构**的文件夹片段：同样是「标签圆角矩形 + 主体圆角矩形」。

    刻意不用手工路径 —— 路径一旦写死就与 PIL 的实现分家，
    以后改了参数两边会对不上。用同一组图元表达，SVG 与 PNG 永远一致。
    """
    r = FOLDER_RADIUS
    return (
        f'  <g fill="#E9ECF1">\n'
        f'    <rect x="{x0}" y="{y0}" width="{TAB_W}" height="{TAB_H * 2.2}" rx="{r}"/>\n'
        f'    <rect x="{x0}" y="{y0 + TAB_H}" width="{x1 - x0}" height="{y1 - y0 - TAB_H}" rx="{r}"/>\n'
        f'  </g>\n'
    )


def svg_arrows() -> str:
    """与 PIL 绘制同构的两条反向箭头。"""
    x0, x1 = ARROW_SPAN
    hl, hw = ARROW_HEAD_LEN, ARROW_HEAD_W
    shaft_len = x1 - x0 - hl
    return (
        '  <g fill="#D77800">\n'
        f'    <rect x="{x0}" y="{ARROW_Y_TOP - ARROW_SHAFT / 2}" width="{shaft_len}" height="{ARROW_SHAFT}"/>\n'
        f'    <polygon points="{x1},{ARROW_Y_TOP} {x1 - hl},{ARROW_Y_TOP - hw / 2} {x1 - hl},{ARROW_Y_TOP + hw / 2}"/>\n'
        f'    <rect x="{x0 + hl}" y="{ARROW_Y_BOTTOM - ARROW_SHAFT / 2}" width="{shaft_len}" height="{ARROW_SHAFT}"/>\n'
        f'    <polygon points="{x0},{ARROW_Y_BOTTOM} {x0 + hl},{ARROW_Y_BOTTOM - hw / 2} {x0 + hl},{ARROW_Y_BOTTOM + hw / 2}"/>\n'
        '  </g>\n'
    )


def write_svg(path: Path) -> None:
    path.write_text(
        f"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <title>FileSync</title>
  <desc>两个地位对等的目录 + 双向同步箭头</desc>
  <rect x="{BADGE_RECT[0]}" y="{BADGE_RECT[1]}" width="{BADGE_RECT[2] - BADGE_RECT[0]}" \
height="{BADGE_RECT[3] - BADGE_RECT[1]}" rx="{BADGE_RADIUS}" fill="#23262E"/>
{svg_arrows()}{svg_folder(*FOLDER_L)}{svg_folder(*FOLDER_R)}</svg>
""",
        encoding="utf-8",
    )


# ---------------------------------------------------------------- .ico 容器

PNG_MAGIC = b"\x89PNG\r\n\x1a\n"


def ico_blob(img: Image.Image, size: int) -> bytes:
    """取某个尺寸的 RT_ICON 字节。

    >=128 用 PNG（体积），其余用 BMP（未压缩像素，测试侧能纯托管解析）。
    """
    buf = io.BytesIO()
    frame = img.resize((size, size), Image.LANCZOS)

    if size >= 128:
        frame.save(buf, format="ICO", sizes=[(size, size)])
    else:
        frame.save(buf, format="ICO", sizes=[(size, size)], bitmap_format="bmp")

    data = buf.getvalue()

    # ICONDIR(6) + ICONDIRENTRY(16) 之后才是图像数据
    count = struct.unpack_from("<H", data, 4)[0]
    offset = 6 + 16 * count

    return data[offset:]


def write_ico(path: Path, entries: list[tuple[int, bytes]]) -> None:
    """自己拼 .ico 容器（为了混用 PNG / BMP 两种条目格式）。"""
    out = bytearray(struct.pack("<HHH", 0, 1, len(entries)))
    offset = 6 + 16 * len(entries)

    for size, blob in entries:
        dim = 0 if size >= 256 else size
        out += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)

    for _, blob in entries:
        out += blob

    path.write_bytes(bytes(out))


# ---------------------------------------------------------------- 主流程

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]


def main() -> int:
    out = Path(sys.argv[1] if len(sys.argv) > 1 else ".")
    out.mkdir(parents=True, exist_ok=True)

    master = render(256)

    for s in SIZES:
        master.resize((s, s), Image.LANCZOS).save(out / f"filesync-{s}.png")

    write_ico(out / "filesync.ico", [(s, ico_blob(master, s)) for s in SIZES])

    write_svg(out / "filesync.svg")
    print(f"written to {out.resolve()}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
