// Makes FieldKit/fieldkit.ico, assets/fieldkit-logo.jpg and brand/card.png from the drawings in this folder.
// To make them again: in a folder outside this repository, run `npm install sharp@0.35.6`, then `node <this repository>/brand/build.mjs`.
// tab.svg: 16 pixels. small.svg: 32 to 64. icon.svg: larger. card.svg: GitHub's preview picture; its text is shapes, so no font is needed.
import { createRequire } from 'node:module';
import { mkdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';

const sharp = createRequire(path.join(process.cwd(), 'x.js'))('sharp');
const root = path.resolve(import.meta.dirname, '..');
const out = (name) => { const file = path.join(root, name); mkdirSync(path.dirname(file), { recursive: true }); return file; };

// density makes the drawing render at the final size, so nothing is scaled afterwards.
const draw = (name, width, base = 64) =>
  sharp(path.join(import.meta.dirname, `${name}.svg`), { density: (72 * width) / base }).flatten();

// An .ico is a 6-byte header, a 16-byte entry per picture, then the pictures themselves (PNG).
const pictures = await Promise.all(
  [['tab', 16], ['small', 32], ['small', 48], ['small', 64], ['icon', 128], ['icon', 256]].map(
    async ([name, size]) => ({ size, png: await draw(name, size).ensureAlpha().png().toBuffer() }),
  ),
);
const header = Buffer.alloc(6 + 16 * pictures.length);
header.writeUInt16LE(1, 2);
header.writeUInt16LE(pictures.length, 4);
let offset = header.length;
pictures.forEach(({ size, png }, i) => {
  const at = 6 + 16 * i;
  header[at] = header[at + 1] = size % 256; // 0 means 256
  header.writeUInt16LE(1, at + 4);
  header.writeUInt16LE(32, at + 6);
  header.writeUInt32LE(png.length, at + 8);
  header.writeUInt32LE(offset, at + 12);
  offset += png.length;
});
writeFileSync(out('FieldKit/fieldkit.ico'), Buffer.concat([header, ...pictures.map((p) => p.png)]));

await draw('icon', 960).jpeg({ quality: 92, chromaSubsampling: '4:4:4' }).toFile(out('assets/fieldkit-logo.jpg'));
await draw('card', 1280, 1280).png().toFile(out('brand/card.png'));
