const fs = require('node:fs');
const { unityObjects } = require('./Build-PrefabLabels.cjs');

const hangul = /[\u1100-\u11ff\u3130-\u318f\uac00-\ud7a3]/u;
const utf8 = new TextDecoder('utf-8', { fatal: true });

function readTable(file) {
  const bytes = fs.readFileSync(file);
  const name = Buffer.from('dnf.str');
  const matches = unityObjects(bytes).objects.filter(({ type, offset, size }) =>
    type === 49 && size >= 16 && bytes.readUInt32LE(offset) === name.length &&
    bytes.subarray(offset + 4, offset + 4 + name.length).equals(name));
  if (matches.length !== 1) throw Error(`${file}: expected one dnf.str TextAsset, found ${matches.length}`);

  const { offset, size } = matches[0];
  const lengthAt = offset + Math.ceil((4 + name.length) / 4) * 4;
  const start = lengthAt + 4;
  const end = start + bytes.readUInt32LE(lengthAt);
  if (end > offset + size) throw Error(`${file}: dnf.str exceeds its TextAsset boundary`);

  const rows = new Map();
  for (const match of utf8.decode(bytes.subarray(start, end)).matchAll(/^(\d+)>([^\r\n]*)\r?$/gm)) {
    const [, id, value] = match;
    if (rows.has(id)) throw Error(`${file}: duplicate dnf.str ID ${id}`);
    rows.set(id, value.trimEnd());
  }
  if (rows.size === 0) throw Error(`${file}: no numeric dnf.str entries`);
  return rows;
}

const [, , originalFile, candidateFile] = process.argv;
if (!originalFile || !candidateFile) {
  throw Error('Usage: node tools/Scan-DnfStrResidual.cjs <original.resources.assets> <candidate.resources.assets>');
}

const original = readTable(originalFile);
const candidate = readTable(candidateFile);
const missing = [...original.keys()].filter(id => !candidate.has(id));
const remaining = [];
for (const [id, text] of candidate) {
  if (!hangul.test(text)) continue;
  const source = original.get(id) ?? null;
  remaining.push({ id, source, text, unchanged: source === text });
}
console.log(JSON.stringify({
  originalFile, candidateFile, originalRows: original.size, candidateRows: candidate.size,
  remainingKoreanRows: remaining.length, missing, remaining,
}, null, 2));
