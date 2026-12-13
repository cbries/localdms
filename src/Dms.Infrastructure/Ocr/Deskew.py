import sys

from PIL import Image, ImageOps


def score(image, angle):
    rotated = image.rotate(-angle, expand=True, fillcolor=255)
    rows = list(rotated.resize((1, rotated.height), Image.Resampling.BOX).getdata())
    return sum((a - b) ** 2 for a, b in zip(rows, rows[1:]))


def main():
    source, target, limit = sys.argv[1:]
    with Image.open(source) as image:
        if int(limit) > 0 and image.width * image.height > int(limit) * 1_000_000:
            print("Bild überschreitet das OCR-Größenlimit.", file=sys.stderr)
            return 2
        image = ImageOps.exif_transpose(image).convert("RGB")
        preview = image.convert("L")
        preview.thumbnail((1200, 1200))
        preview = preview.point(lambda x: 255 if x > 160 else 0)
        scores = [(score(preview, angle), angle) for angle in range(-40, 41, 2)]
        best, angle = max(scores)
        baseline = next(value for value, candidate in scores if candidate == 0)
        if abs(angle) < 4 or best < 200 or best < baseline * 1.35:
            print("Keine eindeutige Schräglage erkannt.")
            return 0
        _, angle = max((score(preview, angle + step / 2), angle + step / 2) for step in range(-3, 4))
        image.rotate(-angle, resample=Image.Resampling.BICUBIC, expand=True, fillcolor="white").save(target)
        print(f"Schräglage um {angle:g} Grad korrigiert.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
