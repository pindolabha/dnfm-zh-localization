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
const zlib=require('node:zlib');
function zipMembers(bytes) {
 const end=bytes.lastIndexOf(Buffer.from([0x50,0x4b,0x05,0x06]));
 if(end<0)throw Error('ZIP end missing');
 let p=bytes.readUInt32LE(end+16);
 const count=bytes.readUInt16LE(end+10), members=[];
 for(let i=0;i<count;i++){
  if(bytes.readUInt32LE(p)!==0x02014b50)throw Error('Bad ZIP index');
  const csize=bytes.readUInt32LE(p+20), size=bytes.readUInt32LE(p+24), offset=bytes.readUInt32LE(p+42);
  const len=bytes.readUInt16LE(p+28), name=bytes.toString('utf8',p+46,p+46+len);
  const method=bytes.readUInt16LE(p+10), start=offset+30+bytes.readUInt16LE(offset+26)+bytes.readUInt16LE(offset+28);
  members.push({name,size,read(){
   const piece=bytes.subarray(start,start+csize);
   if(method!==0&&method!==8)throw Error('Unknown ZIP method');
   const out=method===8?zlib.inflateRawSync(piece):piece;
   if(out.length!==size)throw Error('ZIP length mismatch');
   return out;
  }});
  p+=46+len+bytes.readUInt16LE(p+30)+bytes.readUInt16LE(p+32);
 }
 return members;
}

const crypto = require('node:crypto');
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const [, , source, archive, destination] = process.argv;
if (!source || !archive || !destination)
  throw Error('Usage: node Build-SetEffectsSample.cjs <font sample.assets> <2227.zip> <output sample.assets>');
if (require('node:path').basename(destination).toLowerCase() === 'resources.assets')
  throw Error('Choose a different name for the offline sample.');

const input = fs.readFileSync(source);
if (hash(input) !== '983450c9be216af79b15998d849babecc9ae0e912fe8a2cf025c94e7ce5655bd')
  throw Error('Input must be the verified Windows Shifeng font sample.');
const zip = fs.readFileSync(archive);
if (hash(zip) !== 'e4075a606af5299cbd18f80a12685327cfab67b4ea8210ae0825f7a6ce39b289')
  throw Error('Unexpected Shifeng ZIP build.');
const sourceEntry = zipMembers(zip).find(entry => entry.name === 'com.nexon.mdnf/ec82');
if (!sourceEntry) throw Error('Shifeng dnf.str asset is missing.');
const chineseAsset = sourceEntry.read();

function textAsset(bytes, object) {
  const limit = object.offset + object.size;
  if (nameAt(bytes, object.offset, limit) !== 'dnf.str') throw Error('Unexpected text asset name.');
  const len = bytes.readUInt32LE(object.offset);
  const lengthAt = (object.offset + 4 + len + 3) & ~3;
  const size = bytes.readUInt32LE(lengthAt);
  const start = lengthAt + 4, end = start + size;
  if (end > limit) throw Error('Text asset length exceeds object.');
  return { lengthAt, start, end, text: bytes.toString('utf8', start, end) };
}

const selected = new Set(['1134','1135','1136','1137','1145','1146','1147','6652','9910','9911',
  '536','537','538','539','546','547','548','636','637','638','639','649','650','651','652','654','685','686']);
const replacements = new Map();
const sourceText = textAsset(chineseAsset, unityObjects(chineseAsset).objects[0]).text;
for (const match of sourceText.matchAll(/(?:^|\r?\n)\uFEFF?(\d+)>([^\r\n]*)/g)) {
  if (!selected.has(match[1])) continue;
  if (replacements.has(match[1])) throw Error('Duplicate source ID: ' + match[1]);
  replacements.set(match[1], match[2]);
}
if (replacements.size !== selected.size) throw Error('Some approved translations are missing.');

const original = unityObjects(input);
const object = original.objects.find(entry => entry.id === 412n && entry.type === 49);
if (!object) throw Error('Windows dnf.str asset is missing.');
const target = textAsset(input, object);
const seen = new Set();
const tokens = text => text.match(/\{\d+(?:[^{}]*)\}|%(?:\d+\$)?[\d.+-]*[a-zA-Z%]|<[^<>]*>/g) ?? [];
const updated = target.text.replace(/(^|\r?\n)(\uFEFF?)(\d+)>([^\r\n]*)/g, (line, newline, bom, key, originalText) => {
  if (!selected.has(key)) return line;
  const translation = replacements.get(key);
  if (seen.has(key) || !/[\uAC00-\uD7A3]/.test(originalText) || !/[\u4E00-\u9FFF]/.test(translation) ||
      JSON.stringify(tokens(originalText)) !== JSON.stringify(tokens(translation)))
    throw Error('Text or placeholder check failed for ID ' + key);
  seen.add(key);
  return newline + bom + key + '>' + translation;
});
if (seen.size !== selected.size) throw Error('Verified Windows rows were missing.');

const data = Buffer.from(updated, 'utf8');
const oldEnd = (target.end + 3) & ~3;
const objectEnd = object.offset + object.size;
const block = Buffer.alloc(4 + ((data.length + 3) & ~3));
block.writeUInt32LE(data.length);
data.copy(block,4);
const growth = block.length - (oldEnd - target.lengthAt);
const shift = Math.ceil(growth / 16) * 16;
const output = Buffer.concat([
  input.subarray(0, target.lengthAt), block, input.subarray(oldEnd, objectEnd),
  Buffer.alloc(shift - growth), input.subarray(objectEnd)
]);
output.writeBigUInt64BE(BigInt(output.length), 24);
for (const row of original.objects) {
  if (row.offset >= objectEnd)
    output.writeBigUInt64LE(input.readBigUInt64LE(row.entry + 8) + BigInt(shift), row.entry + 8);
  if (row.id === object.id) output.writeUInt32LE(row.size + growth, row.entry + 16);
}

const rebuilt = new Map(unityObjects(output).objects.map(entry => [entry.id, entry]));
if (rebuilt.size !== original.objects.length) throw Error('Object count changed.');
for (const row of original.objects) {
  const check = rebuilt.get(row.id);
  if (!check || check.type !== row.type) throw Error('Object identity changed.');
  if (row.id === object.id) {
    if (textAsset(output, check).text !== updated) throw Error('Updated strings did not round-trip.');
    continue;
  }
  if (!input.subarray(row.offset, row.offset + row.size).equals(output.subarray(check.offset, check.offset + check.size)))
    throw Error('Another Unity object changed: ' + row.id);
}
fs.writeFileSync(destination, output, { flag: 'wx' });
console.log(JSON.stringify({ patchedRows: seen.size, unchangedObjects: rebuilt.size - 1, sha256: hash(output) }, null, 2));
