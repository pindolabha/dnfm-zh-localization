const fs = require('node:fs');
function unityObjects(b) {
  const version=b.readUInt32BE(8);
  if(version!==22||b[16]!==0)throw Error('Only little-endian version 22 is supported.');
  const fileSize=Number(b.readBigUInt64BE(24)), data=Number(b.readBigUInt64BE(32));
  if(fileSize>b.length||data>=fileSize)throw Error('File size/offset mismatch.');
  let p=b.indexOf(0,48)+1;
  p+=4;
  const trees=b[p++]!==0;
  const next=()=>{const n=b.readInt32LE(p);p+=4;return n;};
  const typeCount=next();
  if(typeCount<0||typeCount>5000)throw Error('Invalid types.');
  const types=[];
  for(let i=0;i<typeCount;i++){
    const id=next();
    p+=3+(id===114?16:0)+16;
    if(trees){
      const nodes=next(),strings=next();
      p+=32*nodes+strings;
      const deps=next(); p+=deps*4;
    }
    types.push(id);
  }
  const count=next();
  if(count<0||count>100000)throw Error('Invalid object count: '+count);
  const objects=[];
  for(let i=0;i<count;i++){
    p=(p+3)&~3;
    const id=b.readBigInt64LE(p), offset=data+Number(b.readBigUInt64LE(p+8));
    const size=b.readUInt32LE(p+16), type=types[b.readInt32LE(p+20)];
    if(offset+size>fileSize||type===undefined)throw Error('Object range/type invalid.');
    objects.push({id,offset,size,type,entry:p});
    p+=24;
  }
  return {objects,fileSize,data,trees};
}
function nameAt(b,p,limit) {
  const size=b.readUInt32LE(p);
  return size<200&&p+4+size<=limit?b.toString('utf8',p+4,p+4+size):'';
}

const crypto = require('node:crypto');
const path = require('node:path');

const baseHash = '624eb744bdbf603728fb80308d2de1c232db6e4e098464f48315fdf4a6972f5b';
const sha256 = data => crypto.createHash('sha256').update(data).digest('hex');
const [, , source, destination] = process.argv;
if (!source || !destination) throw Error('Usage: node Build-TownFontSample.cjs <original resources.assets> <output sample.assets>');
if (path.basename(destination).toLowerCase() === 'resources.assets')
  throw Error('Give the offline sample a distinct filename.');
const original = fs.readFileSync(source);
if (sha256(original) !== baseHash) throw Error('Unsupported resources.assets build.');

const { objects, fileSize } = unityObjects(original);
if (fileSize !== original.length) throw Error('Unexpected trailer.');
const fonts = [
  { id: 466n, sfnt: 7240240, family: 'DNF Forged Blade' },
  { id: 467n, sfnt: 12246876, family: 'Pretendard' }
];
const fallback = Buffer.from('Noto Sans SC', 'utf8');
const extra = Buffer.alloc(4 + fallback.length);
extra.writeUInt32LE(fallback.length, 0);
fallback.copy(extra, 4);
if (extra.length % 16 !== 0) throw Error('Unexpected alignment for fallback family name.');

for (const font of fonts) {
  font.object = objects.find(o => o.type === 128 && o.id === font.id);
  if (!font.object || font.sfnt < font.object.offset + 4) throw Error('Font resource missing.');
  const fontBytes = original.readUInt32LE(font.sfnt - 4);
  const tail = (font.sfnt + fontBytes + 3) & ~3;
  font.countAt = tail + 12;
  const sizeAt = font.countAt + 4;
  const size = original.readUInt32LE(sizeAt);
  font.insertAt = (sizeAt + 4 + size + 3) & ~3;
  if (font.insertAt >= font.object.offset + font.object.size ||
      original.readUInt32LE(font.countAt) !== 1 ||
      nameAt(original, sizeAt, font.object.offset + font.object.size) !== font.family)
    throw Error('Unexpected native font fallback list for ' + font.family);
}

const pieces = [];
let cursor = 0;
for (const font of fonts) {
  pieces.push(original.subarray(cursor, font.insertAt), extra);
  cursor = font.insertAt;
}
pieces.push(original.subarray(cursor));
const output = Buffer.concat(pieces);
output.writeBigUInt64BE(BigInt(output.length), 24);

const shift = offset => fonts.filter(font => font.insertAt <= offset).length * extra.length;
for (const object of objects) {
  const relativeStart = original.readBigUInt64LE(object.entry + 8);
  output.writeBigUInt64LE(relativeStart + BigInt(shift(object.offset)), object.entry + 8);
  if (fonts.some(font => font.id === object.id))
    output.writeUInt32LE(object.size + extra.length, object.entry + 16);
}
for (const font of fonts) output.writeUInt32LE(2, font.countAt + shift(font.countAt));

const rebuilt = unityObjects(output);
const records = new Map(rebuilt.objects.map(object => [object.id, object]));
if (records.size !== objects.length) throw Error('The Unity object table changed.');
for (const before of objects) {
  const after = records.get(before.id);
  if (!after || before.type !== after.type) throw Error('Unity object identity changed.');
  const font = fonts.find(item => item.id === before.id);
  const originalRecord = original.subarray(before.offset, before.offset + before.size);
  const changed = output.subarray(after.offset, after.offset + after.size);
  if (!font) {
    if (!originalRecord.equals(changed)) throw Error('Unrelated object changed: ' + before.id);
    continue;
  }
  const inserted = font.insertAt - before.offset;
  const count = font.countAt - before.offset;
  if (!changed.subarray(inserted, inserted + extra.length).equals(extra) ||
      changed.readUInt32LE(count) !== 2) throw Error('Fallback entry did not round-trip.');
  const restored = Buffer.concat([changed.subarray(0, inserted), changed.subarray(inserted + extra.length)]);
  restored.writeUInt32LE(1, count);
  if (!restored.equals(originalRecord)) throw Error('Unrelated font data changed.');
}

fs.writeFileSync(destination, output, { flag: 'wx' });
console.log(JSON.stringify({ sample: path.resolve(destination), originalSha256: sha256(original),
  sampleSha256: sha256(output), fontFamilies: fonts.map(font => font.family), fallback: fallback.toString('utf8'),
  otherUnityObjectsVerified: objects.length - fonts.length }, null, 2));
