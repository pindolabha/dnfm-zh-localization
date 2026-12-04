const fs = require('node:fs');
const folder = 'D:/DNFM/DNFM_Data/StreamingAssets/bundles/';
function expand(input, size, type) {
  if (type === 0) { if (input.length !== size) throw Error('raw size'); return input; }
  if (![2, 3].includes(type)) throw Error('codec ' + type);
  const out = Buffer.allocUnsafe(size);
  let p = 0, w = 0;
  const len = n => { if (n === 15) { let v; do { v = input[p++]; if (v === undefined) throw Error('overrun'); n += v; } while (v === 255); } return n; };
  while (p < input.length) {
    const token = input[p++];
    const a = len(token >>> 4);
    if (p + a > input.length || w + a > size) throw Error('literal');
    input.copy(out, w, p, p + a); p += a; w += a;
    if (p === input.length) break;
    const distance = input.readUInt16LE(p); p += 2;
    const n = len(token & 15) + 4;
    if (distance < 1 || distance > w || w + n > size) throw Error('match');
    for (let i = 0; i < n; i++, w++) out[w] = out[w - distance];
  }
  if (w !== size) throw Error('short output');
  return out;
}
function unpack(file) {
 const b = Buffer.isBuffer(file) ? file : fs.readFileSync(folder + file);
 const align = p => p + (16 - p % 16) % 16;
 let p = 12;
 p = b.indexOf(0,p) + 1; p = b.indexOf(0,p) + 1;
 const compressed = b.readUInt32BE(p+8), uncompressed=b.readUInt32BE(p+12), flags=b.readUInt32BE(p+16);
 p = align(p + 20);
 const headerEnd = p;
 const infoAt = flags & 0x80 ? b.length-compressed : p;
 const info = expand(b.subarray(infoAt,infoAt+compressed),uncompressed,flags&63);
 if (!(flags & 0x80)) p += compressed;
 if (flags & 0x200) p = align(p);
 let q = 16;
 const count = info.readUInt32BE(q); q += 4;
 const sections = [];
 for(let j=0;j<count;j++) {
   const total=info.readUInt32BE(q), stored=info.readUInt32BE(q+4), mode=info.readUInt16BE(q+8);
   sections.push(expand(b.subarray(p,p+stored),total,mode&63)); p+=stored; q+=10;
 }
 const fileCount=info.readUInt32BE(q); q+=4;
 const names=[], directories=[];
 for(let j=0;j<fileCount;j++) {
   const offset=Number(info.readBigUInt64BE(q)), size=Number(info.readBigUInt64BE(q+8)); q+=20; const end=info.indexOf(0,q);
   names.push(info.toString('ascii',q,end)); directories.push({ name:names.at(-1), offset, size }); q=end+1;
 }
 return { data:Buffer.concat(sections), names, directories, info, headerEnd, flagOffset: b.indexOf(0,b.indexOf(0,12)+1)+17 };
}function unityObjects(b) {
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
  const scripts=next();
  if(scripts<0||scripts>10000) throw Error('Invalid script count');
  for(let i=0;i<scripts;i++){p+=4;p=(p+3)&~3;p+=8;}
  const n=next(), external=[];
  if(n<0||n>5000)throw Error('Invalid externals');
  for(let i=0;i<n;i++){
    p=b.indexOf(0,p)+1+20;
    const stop=b.indexOf(0,p);
    external.push(b.toString('utf8',p,stop)); p=stop+1;
  }
  return {objects,fileSize,data,trees,external};
}
function nameAt(b,p,limit) {
  const size=b.readUInt32LE(p);
  return size<200&&p+4+size<=limit?b.toString('utf8',p+4,p+4+size):'';
}


const path = require('node:path');
const crypto = require('node:crypto');
const digest = bytes => crypto.createHash('sha256').update(bytes).digest('hex').toUpperCase();

const claim = ['\uC77C\uAD04 \uBC1B\uAE30', '\u4E00\u952E\u9886\u53D6'];
const rules = [
 ['ui_scene_passmainwindow_uisublayer_passbody_aradpass.npk','3431882A7518908D348C25C50A9A817785E541E2E442BE86BAFE214892073ABD',[
   [...claim,4], ['\uCD5C\uC885\uBCF4\uC0C1 \uBBF8\uB9AC\uBCF4\uAE30 Lv.80','\u6700\u7EC8\u5956\u52B1\u9884\u89C8 Lv.80',2]
 ]],
 ['ui_scene_passmainwindow_uisublayer_passbody_avatarpass.npk','55F1FD4B4A80BD05DAA935D3665334BC7730F0DAF86DBD95DBE1C044DB037BC3',[[...claim,4]]],
 ['ui_scene_battlepassmainwindow_uisublayer.npk','B91667CECF62770E4C59854EFE2A391A2B4FDC7E1EC61F4861F01444B475F4D7',[[...claim,2]]],
 ['ui_scene_avatarpassmainwindow_uisublayer.npk','5D44C7BBD67B4422E95DBA32D75942BFCE9BBC174D37FA678D0EC29A6ACEE026',[[...claim,2]]],
 ['ui_scene_mixedboxitemlistpopupui.npk','15244BF6E1C349A58DF9832D7E0502C1DC37B82CA70CE31DDB7BAA3EF88441C8',[
   ['\uB418\uB3CC\uB9AC\uAE30','\u8FD8\u539F\u9884\u89C8',1]
 ]]
];

const align = (n, width) => Math.ceil(n / width) * width;
function repack(original, archive, payload) {
  const info = Buffer.from(archive.info);
  const count = info.readUInt32BE(16);
  let cursor = 20;
  for (let i = 0; i < count; i++, cursor += 10) {
    const size = info.readUInt32BE(cursor);
    info.writeUInt32BE(size, cursor + 4);
    info.writeUInt16BE(info.readUInt16BE(cursor + 8) & ~63, cursor + 8);
  }
  const header = Buffer.from(original.subarray(0, archive.headerEnd));
  const flagAt = archive.flagOffset;
  const flags = header.readUInt32BE(flagAt) & ~(0x80 | 63);
  header.writeUInt32BE(info.length, flagAt - 8);
  header.writeUInt32BE(info.length, flagAt - 4);
  header.writeUInt32BE(flags, flagAt);
  const infoEnd = header.length + info.length;
  const padding = Buffer.alloc((flags & 0x200) ? align(infoEnd, 16) - infoEnd : 0);
  header.writeBigUInt64BE(BigInt(infoEnd + padding.length + payload.length), flagAt - 16);
  return Buffer.concat([header, info, padding, payload]);
}

function findLabelFields(archive, label) {
  const before = Buffer.from(label), capacity = align(before.length, 4);
  const fields = [];
  for (const member of archive.directories) {
    if (/\.(resS|resource)$/.test(member.name)) continue;
    const section = archive.data.subarray(member.offset, member.offset + member.size);
    for (const object of unityObjects(section).objects) {
      if (object.type !== 114) continue;
      const end = object.offset + object.size;
      for (let at = section.indexOf(before, object.offset + 4);
           at >= 0 && at + capacity <= end; at = section.indexOf(before, at + before.length)) {
        if ((at - object.offset) % 4 !== 0 || section.readUInt32LE(at - 4) !== before.length) continue;
        if (!section.subarray(at + before.length, at + capacity).every(byte => byte === 0)) continue;
        fields.push({ offset: member.offset + at, anchor: [
          object.id.toString(), at - object.offset, digest(section.subarray(object.offset, end))
        ].join(':') });
      }
    }
  }
  return fields;
}

function ruleAnchors(archive, labels) {
  return Object.fromEntries(labels.map(([label]) => [
    label, findLabelFields(archive, label).map(field => field.anchor).sort()
  ]));
}

function anchorsMatch(current, baseline, labels) {
  return labels.every(([label, , expected]) => current[label]?.length === expected &&
    baseline?.[label]?.length === expected &&
    current[label].every((entry, index) => entry === baseline[label][index]));
}

function build(game, output, baselinePath, selectedRules = rules) {
  if (!game || !output) throw Error('Usage: node Build-PrefabLabels.cjs <game root> <new output directory> [verified baseline.json or -] [--activity]');
  const baseline = baselinePath ? JSON.parse(fs.readFileSync(baselinePath, 'utf8')) : null;
  if (baseline && baseline.format !== 'dnfm-ui-resource-inventory-v1') throw Error('Unsupported baseline.');
  const gamePath = fs.realpathSync(game);
  const destination = path.resolve(output);
  if (path.relative(gamePath, destination).split(path.sep)[0] !== '..' &&
      !path.isAbsolute(path.relative(gamePath, destination))) throw Error('Output must be outside the game directory.');
  const bundlePath = path.join(gamePath, 'DNFM_Data', 'StreamingAssets', 'bundles');
  const outputFiles = [];
  for (const [name, originalHash, labels] of selectedRules) {
    const raw = fs.readFileSync(path.join(bundlePath, name));
    const sourceHash = digest(raw);
    const archive = unpack(raw);
    if (sourceHash !== originalHash &&
        !anchorsMatch(ruleAnchors(archive, labels), baseline?.files?.[name]?.ruleAnchors, labels))
      throw Error('Unsupported resource or changed target object: ' + name);
    const data = Buffer.from(archive.data);
    const changes = [];
    for (const [oldText, newText, expected] of labels) {
      const before = Buffer.from(oldText);
      const capacity = align(before.length, 4);
      let edited = Buffer.from(newText);
      if (edited.length > capacity) throw Error('Translation does not fit the serialized field.');
      if (align(edited.length, 4) < capacity)
        edited = Buffer.concat([edited, Buffer.alloc(capacity - 3 - edited.length, 32)]);
      const fields = findLabelFields(archive, oldText);
      if (fields.length !== expected) throw Error(name + ': unexpected match count for ' + oldText + ' (' + fields.length + ')');
      for (const {offset} of fields) {
        data.fill(0, offset, offset + capacity);
        data.writeUInt32LE(edited.length, offset - 4);
        edited.copy(data, offset);
        changes.push({ offset, before, capacity, edited });
      }
    }
    const packed = repack(raw, archive, data);
    const replay = unpack(packed);
    if (!replay.data.equals(data) || JSON.stringify(replay.directories) !== JSON.stringify(archive.directories))
      throw Error('Bundle round trip did not preserve the archive layout: ' + name);
    const restored = Buffer.from(replay.data);
    for (const item of changes) {
      const {offset, before, capacity, edited} = item;
      if (restored.readUInt32LE(offset - 4) !== edited.length ||
          !restored.subarray(offset, offset + edited.length).equals(edited))
        throw Error('Rebuilt field does not match translation.');
      restored.writeUInt32LE(before.length, offset - 4);
      restored.fill(0, offset, offset + capacity);
      before.copy(restored, offset);
    }
    if (!restored.equals(archive.data)) throw Error('Unexpected secondary payload change: ' + name);
    outputFiles.push({ name, originalSha256: sourceHash, patchedSha256: digest(packed), count: changes.length, packed });
  }

  fs.mkdirSync(destination);
  for (const f of outputFiles) fs.writeFileSync(path.join(destination,f.name),f.packed,{ flag:'wx' });
  const manifest = outputFiles.map(({packed,...metadata}) => metadata);
  fs.writeFileSync(path.join(destination,'prefab-labels.json'),JSON.stringify(manifest,null,2),{ flag:'wx' });
  console.log(JSON.stringify(manifest,null,2));
}

module.exports = { unpack, unityObjects, rules, ruleAnchors, anchorsMatch, digest };
if (require.main === module) {
  const [, , game, output, baselinePath, preset] = process.argv;
  if (preset && !['--activity', '--shop'].includes(preset)) throw Error('Unknown preset: ' + preset);
  const selectedRules = preset === '--activity'
    ? JSON.parse(fs.readFileSync(path.join(__dirname, 'config/scene/activity-scene-labels.json'), 'utf8'))
    : preset === '--shop'
    ? JSON.parse(fs.readFileSync(path.join(__dirname, 'config/scene/shop-scene-labels.json'), 'utf8'))
    : rules;
  build(game, output, baselinePath === '-' ? undefined : baselinePath, selectedRules);
}
