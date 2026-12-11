"""生成「知库」应用图标：程序化绘制，保证任意尺寸都锐利。

设计：圆角方形（squircle 感）蓝色渐变底 + 三层错位堆叠的白色知识薄片 + 青色向量节点。
输出 1024 主图、多尺寸 PNG，以及 Windows .ico（16~256）。
"""
import os
from PIL import Image, ImageDraw

OUT = r"F:\C#\AIKnowledgeBase\src\AIKnowledgeBase.App\Assets"
SIZE = 1024
SS = 4                      # 超采样倍数
W = SIZE * SS

TOP = (62, 139, 240)        # #3E8BF0
BOTTOM = (26, 90, 196)      # #1A5AC4
WHITE = (255, 255, 255)
TEAL = (35, 211, 234)       # #23D3EA


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def build() -> Image.Image:
    # 1) 底板：垂直渐变 + 圆角遮罩
    grad = Image.new("RGB", (W, W), TOP)
    px = grad.load()
    for y in range(W):
        c = lerp(TOP, BOTTOM, y / (W - 1))
        for x in range(W):
            px[x, y] = c

    mask = Image.new("L", (W, W), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, W - 1, W - 1], radius=int(W * 0.225), fill=255)

    icon = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    icon.paste(grad, (0, 0), mask)

    # 2) 三层薄片：像一叠错位的知识卡片，越靠上越实，小尺寸也有清晰的"叠"感
    layer = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    w = int(W * 0.47)
    h = int(W * 0.175)
    r = int(W * 0.045)
    # (左边距, 上边距, 不透明度)：上一层往右上错开，形成堆叠层次
    cards = [
        (0.185, 0.560, 165),
        (0.265, 0.415, 210),
        (0.345, 0.270, 255),
    ]
    for lx, ty, a in cards:
        x0, y0 = int(W * lx), int(W * ty)
        d.rounded_rectangle([x0, y0, x0 + w, y0 + h], radius=r, fill=WHITE + (a,))
    icon = Image.alpha_composite(icon, layer)

    # 3) 顶部薄片右上的向量节点
    node = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    nd = ImageDraw.Draw(node)
    cx, cy = int(W * (0.345 + 0.47 - 0.075)), int(W * (0.270 + 0.175 / 2))
    rad = int(W * 0.042)
    nd.ellipse([cx - rad, cy - rad, cx + rad, cy + rad], fill=TEAL + (255,))
    icon = Image.alpha_composite(icon, node)

    return icon.resize((SIZE, SIZE), Image.LANCZOS)


def main():
    os.makedirs(OUT, exist_ok=True)
    master = build()
    master.save(os.path.join(OUT, "app-icon-1024.png"))

    for s in (512, 256, 128, 64, 48, 32):
        master.resize((s, s), Image.LANCZOS).save(os.path.join(OUT, f"app-icon-{s}.png"))

    ico_sizes = [(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (24, 24), (16, 16)]
    master.save(os.path.join(OUT, "app-icon.ico"), sizes=ico_sizes)

    print("saved:", sorted(os.listdir(OUT)))


if __name__ == "__main__":
    main()