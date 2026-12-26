"""Draws Safelight.ico: a hanging lamp on a blue tile.

    python3 icon.py [folder for the SVG files]

Needs Pillow and Firefox, which turns the SVG drawings into pixels.
Every size is a drawing of its own, with the edges on whole pixels. All drawings use a 256 x 256 field.
"""
import pathlib
import shutil
import subprocess
import sys
import tempfile

from PIL import Image

SIZES = [256, 128, 64, 48, 32, 24, 20, 16]
LAMP, BULB = '#10264b', '#ffd865'

TILE = '''<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 256 256">
<defs>
<clipPath id="tile"><rect width="256" height="256" rx="56"/></clipPath>
<linearGradient id="sky" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#3a86d6"/><stop offset="1" stop-color="#6cb6e4"/></linearGradient>
<linearGradient id="light" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff3cf" stop-opacity=".85"/><stop offset="1" stop-color="#fff3cf" stop-opacity="0"/></linearGradient>
<linearGradient id="strong" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff3cf" stop-opacity=".95"/><stop offset="1" stop-color="#fff3cf" stop-opacity=".2"/></linearGradient>
</defs>
<g clip-path="url(#tile)">
<rect width="256" height="256" fill="url(#sky)"/>
{lamp}
</g>
</svg>
'''


def large(rim, cord):
    """48 pixels and up. rim: lower edge of the shade, cord: its width."""
    top = rim - 84
    return f'''<path d="M72 {rim - 4}H184L250 262H6z" fill="url(#light)"/>
<path d="M92 {rim - 4}a36 36 0 0 0 72 0z" fill="{BULB}"/>
<rect x="{128 - cord / 2}" y="-2" width="{cord}" height="{top}" fill="{LAMP}"/>
<path d="M115 {top + 8}v-10q0-7 7-7h12q7 0 7 7v10z" fill="{LAMP}"/>
<path d="M44 {rim - 5}C44 {rim - 52.1:.1f} 77.6 {top} 128 {top}S212 {rim - 52.1:.1f} 212 {rim - 5}q0 5 -5 5H49q-5 0 -5 -5z" fill="{LAMP}"/>'''


def small(size, rim, half, neck, bulb, cord=1):
    """Up to 32 pixels, measured in pixels of that size: the same picture as the large one, only on whole pixels.
    half: half the width of the shade and its height, neck: half the width of the neck (0: none), bulb: radius,
    cord: how dark it is, because it is always two pixels wide."""
    px, mid, top = 256 / size, size / 2, rim - half

    def at(*values):
        return ' '.join(f'{v * px:.2f}' for v in values)

    parts = [f'<path d="M{at(mid - half + 2, rim)}L{at(mid + half - 2, rim)}L{at(size - .5, size)}L{at(.5, size)}z" fill="url(#strong)"/>',
             f'<path d="M{at(mid - 1, 0)}h{at(2)}v{at(top + 1)}h{at(-2)}z" fill="{LAMP}" opacity="{cord}"/>']
    if neck:
        parts.append(f'<path d="M{at(mid - neck, top - 1)}h{at(2 * neck)}v{at(2)}h{at(-2 * neck)}z" fill="{LAMP}"/>')
    parts.append(f'<path d="M{at(mid - bulb, rim)}a{at(bulb, bulb)} 0 0 0 {at(2 * bulb, 0)}z" fill="{BULB}"/>')
    parts.append(f'<path d="M{at(mid - half, rim)}C{at(mid - half, rim - half * .62, mid - half * .6, top, mid, top)}'
                 f'S{at(mid + half, rim - half * .62, mid + half, rim)}z" fill="{LAMP}"/>')
    return '\n'.join(parts)


LAMPS = {
    256: large(146, 6), 128: large(146, 8), 64: large(148, 8), 48: large(149.333, 10.667),
    32: small(32, 18, 11, 2, 5, .8), 24: small(24, 14, 8, 2, 3, .7), 20: small(20, 11, 7, 0, 3, .65), 16: small(16, 9, 5, 0, 2, .6),
}


def screenshot(folder, background, left):
    """All sizes side by side on one page."""
    images = ''.join(f'<img src="{s}.svg" style="position:absolute;left:{left[s]}px;top:0">' for s in SIZES)
    page, shot = folder / 'page.html', folder / 'page.png'
    page.write_text(f'<!DOCTYPE html><body style="margin:0;background:{background}">{images}')
    shot.unlink(missing_ok=True)
    subprocess.run(['firefox', '--headless', '--no-remote', '--profile', str(folder / 'profile'), '--screenshot', str(shot),
                    f'--window-size={left[SIZES[-1]] + 40},256', page.as_uri()], check=True, capture_output=True, timeout=60)
    with Image.open(shot) as image:
        return image.convert('RGB')


def transparent(black, white):
    """The same picture on black and on white gives the exact transparency."""
    result = Image.new('RGBA', black.size)
    b, w, r = black.load(), white.load(), result.load()
    for y in range(black.height):
        for x in range(black.width):
            alpha = 255 - round(sum(p - q for p, q in zip(w[x, y], b[x, y])) / 3)
            if alpha > 0:
                r[x, y] = (*(min(255, round(c * 255 / alpha)) for c in b[x, y]), min(255, alpha))
    return result


def main():
    if not shutil.which('firefox'):
        sys.exit('Firefox is not in PATH')
    left = {s: sum(SIZES[:n]) + 4 * n for n, s in enumerate(SIZES)}
    # In the home folder, because Firefox from a snap cannot read /tmp
    with tempfile.TemporaryDirectory(dir=pathlib.Path.home(), prefix='safelight-icon-') as name:
        folder = pathlib.Path(name)
        (folder / 'profile').mkdir()
        for s in SIZES:
            (folder / f'{s}.svg').write_text(TILE.format(size=s, lamp=LAMPS[s]))
        black, white = (screenshot(folder, c, left) for c in ('#000', '#fff'))
        if len(sys.argv) > 1:
            target = pathlib.Path(sys.argv[1])
            target.mkdir(parents=True, exist_ok=True)
            for s in SIZES:
                shutil.copy(folder / f'{s}.svg', target)
    icons = [transparent(black.crop(box), white.crop(box)) for box in ((left[s], 0, left[s] + s, s) for s in SIZES)]
    icons[0].save(pathlib.Path(__file__).with_name('Safelight.ico'), sizes=[(s, s) for s in SIZES], append_images=icons[1:])


if __name__ == '__main__':
    main()
