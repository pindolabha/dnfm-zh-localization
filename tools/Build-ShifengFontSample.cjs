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
}const zlib=require('node:zlib');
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
function getFont(b,o){
 const start=o.offset,end=start+o.size;
 for(const signature of [Buffer.from([0,1,0,0]),Buffer.from('OTTO')]){
  for(let p=b.indexOf(signature,start);p>=start&&p+12<end;p=b.indexOf(signature,p+4)){
   const count=b.readUInt16BE(p+4);
   if(count<5||count>60||p+12+count*16>end)continue;
   const map=new Map();
   for(let i=0;i<count;i++){const q=p+12+16*i;map.set(b.toString('ascii',q,q+4),b.readUInt32BE(q+8));}
   if(!['head','cmap','name','maxp'].every(k=>map.has(k)))continue;
   const n=b.readUInt32LE(p-4);
   if(p+n>end)continue;
   return {start:p,size:n,data:b.subarray(p,p+n),cmap:map.get('cmap'),name:map.get('name')};
  }
 }
 throw Error('Font missing');
}
function coverage(font, text){
 const b=font.data,t=font.cmap,u16=p=>b.readUInt16BE(p),u32=p=>b.readUInt32BE(p);
 const subtables=[];
 for(let i=0;i<u16(t+2);i++){
   const p=t+4+8*i,platform=u16(p),encoding=u16(p+2);
   if(platform===0||platform===3&&[1,10].includes(encoding))subtables.push(t+u32(p+4));
 }
 function present(cp){
   for(const s of subtables){
    if(u16(s)===12){
     for(let i=0;i<u32(s+12);i++){const p=s+16+12*i,a=u32(p),z=u32(p+4);if(cp>=a&&cp<=z&&u32(p+8)+cp-a>0)return true;}
    }
    if(u16(s)===4&&cp<=0xffff){
     const n=u16(s+6)/2,last=s+14,first=last+2*n+2,delta=first+2*n,range=delta+2*n;
     for(let i=0;i<n;i++){
      if(cp<u16(first+2*i)||cp>u16(last+2*i)) continue;
      const r=range+2*i, distance=u16(r), d=u16(delta+2*i);
      if(distance===0){if(((cp+d)&65535)!==0)return true;continue;}
      const glyph=u16(r+distance+2*(cp-u16(first+2*i)));
      if(glyph!==0&&((glyph+d)&65535)!==0)return true;
     }
    }
   }
   return false;
 }
 const probes=[...new Set(text)];
 return {total:probes.length, missing:probes.filter(c=>!present(c.codePointAt(0))).join('')};
}


const crypto = require('node:crypto');
const path = require('node:path');
const sha256 = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const [, , source, archive, destination] = process.argv;
if (!source || !archive || !destination) throw Error(
  'Usage: node Build-ShifengFontSample.cjs <original resources.assets> <2227.zip> <offline sample.assets>');
if (path.basename(destination).toLowerCase() === 'resources.assets')
  throw Error('Give the offline sample a distinct filename.');
const original = fs.readFileSync(source);
if (sha256(original) !== '624eb744bdbf603728fb80308d2de1c232db6e4e098464f48315fdf4a6972f5b')
  throw Error('Unsupported Windows resources.assets build.');
const entry = zipMembers(fs.readFileSync(archive)).find(member => member.name === 'com.nexon.mdnf/f6bc');
if (!entry) throw Error('The expected Shifeng font member is missing.');
const android = entry.read();
const sourceObject = unityObjects(android).objects.find(object => object.type === 128);
if (!sourceObject || nameAt(android, sourceObject.offset, sourceObject.offset + sourceObject.size) !== 'Pretendard-Medium')
  throw Error('Unexpected Shifeng font object.');
const replacement = getFont(android, sourceObject);
if (sha256(replacement.data) !== 'f35218eb0635bde4fb53e38976105e3078490d74fce3a150101e18679671e3b2')
  throw Error('Unexpected Shifeng font payload.');

const model = unityObjects(original);
const target = model.objects.find(object => object.type === 128 && object.id === 467n);
if (!target || nameAt(original, target.offset, target.offset + target.size) !== 'Pretendard-Medium')
  throw Error('Unexpected Windows font object.');
const previous = getFont(original, target);
const start = previous.start - 4;
const oldEnd = (previous.start + previous.size + 3) & ~3;
const objectEnd = target.offset + target.size;
const buffer = Buffer.alloc(4 + ((replacement.size + 3) & ~3));
buffer.writeUInt32LE(replacement.size);
replacement.data.copy(buffer, 4);
const objectGrowth = buffer.length - (oldEnd - start);
const padding = Buffer.alloc((16 - objectGrowth % 16) % 16);
const shift = objectGrowth + padding.length;
const output = Buffer.concat([
  original.subarray(0, start), buffer, original.subarray(oldEnd, objectEnd), padding, original.subarray(objectEnd)
]);
output.writeBigUInt64BE(BigInt(output.length), 24);
for (const object of model.objects) {
  if (object.offset >= objectEnd)
    output.writeBigUInt64LE(original.readBigUInt64LE(object.entry + 8) + BigInt(shift), object.entry + 8);
  if (object.id === target.id)
    output.writeUInt32LE(object.size + objectGrowth, object.entry + 16);
}

const verified = new Map(unityObjects(output).objects.map(object => [object.id, object]));
if (verified.size !== model.objects.length) throw Error('Unity object count changed.');
for (const before of model.objects) {
  const after = verified.get(before.id);
  if (!after || before.type !== after.type) throw Error('Unity object identity changed.');
  const old = original.subarray(before.offset, before.offset + before.size);
  const actual = output.subarray(after.offset, after.offset + after.size);
  if (before.id !== target.id && !old.equals(actual)) throw Error('Unrelated resource changed: ' + before.id);
  if (before.id === target.id) {
    const font = getFont(output, after);
    if (!font.data.equals(replacement.data) ||
        !actual.subarray(0, start - target.offset).equals(old.subarray(0, start - target.offset)) ||
        !actual.subarray(start - target.offset + buffer.length).equals(old.subarray(oldEnd - target.offset)))
      throw Error('The font object did not round-trip.');
  }
}
const probes = coverage(replacement,
  '\u4e2d\u592e\u516c\u56ed\u90ae\u7bb1\u5546\u5e97\u80cc\u5305\u8d5b\u4e3d\u4e9a\u6d3b\u52a8\u9996\u5145\u72ac\u591c\u53c9');
if (probes.missing) throw Error('Shifeng font failed the town label glyph probes.');
fs.writeFileSync(destination, output, { flag: 'wx' });
console.log(JSON.stringify({ sample: path.resolve(destination), sha256: sha256(output),
  untouchedObjects: model.objects.length - 1, glyphsVerified: probes.total }, null, 2));
