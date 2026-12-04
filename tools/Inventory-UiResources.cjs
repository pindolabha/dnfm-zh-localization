const fs = require('node:fs');
const path = require('node:path');
const { unpack, unityObjects, rules, ruleAnchors, anchorsMatch, digest } = require('./Build-PrefabLabels.cjs');

const schema = 'dnfm-ui-resource-inventory-v1';
const activityAtlasNames = new Set(Object.keys(require('./config/atlas/activity-atlas-labels.json')));
const activitySceneRules = require('./config/scene/activity-scene-labels.json');
const knownRules = new Map([...rules, ...activitySceneRules].map(([name, hash, labels]) => [name, { hash, labels }]));
const utf8 = new TextDecoder('utf-8', { fatal: true });

function category(name) {
  if (activityAtlasNames.has(name)) return 'event-or-pass-image';
  if (/^sprite_item_title_.*\.npk$/i.test(name)) return 'title-image';
  if (/^ui_(?:scene|atlas|rawimage)_.*(?:event|promotion|collab|attendance|battlepass|aradpass|avatarpass|bladepass|passmainwindow|\.pass).*\.npk$/i.test(name))
    return name.startsWith('ui_scene_') ? 'event-or-pass-scene' : 'event-or-pass-image';
  if (knownRules.has(name)) return 'scene';
  return null;
}

function sceneCandidates(archive) {
  const labels = new Set();
  for (const member of archive.directories) {
    if (/\.(resS|resource)$/.test(member.name)) continue;
    const bytes = archive.data.subarray(member.offset, member.offset + member.size);
    for (const object of unityObjects(bytes).objects) {
      if (object.type !== 114) continue;
      const end = object.offset + object.size;
      for (let start = object.offset + 4; start + 4 < end; start += 4) {
        const size = bytes.readUInt32LE(start - 4);
        if (size < 6 || size > 192 || start + size > end) continue;
        const part = bytes.subarray(start, start + size);
        if (!part.some(byte => byte >= 0xea && byte <= 0xed) || part.includes(0)) continue;
        try {
          const text = utf8.decode(part);
          if (/[\uAC00-\uD7A3].*[\uAC00-\uD7A3]/s.test(text) && !/[\x00-\x08\x0b\x0c\x0e-\x1f]/.test(text))
            labels.add(text);
        } catch (error) {
          if (!(error instanceof TypeError)) throw error;
        }
        if (labels.size === 40) return [...labels];
      }
    }
  }
  return [...labels];
}

function imageCandidates(archive) {
  const names = archive.data.toString('latin1').match(/[a-z0-9_][a-z0-9_./-]{4,105}/gi) ?? [];
  return [...new Set(names.filter(name => /(?:^|_)(?:title|btn|imgtext|reward|day|logo)|txt|\.img_[0-9]+$/i.test(name)))].slice(0, 35);
}

function inventory(root, baseline) {
  const directory = path.join(root, 'DNFM_Data', 'StreamingAssets', 'bundles');
  const files = {};
  const changes = { added: [], changed: [], unchanged: 0, removed: [] };
  const entries = fs.readdirSync(directory, { withFileTypes: true }).filter(entry => entry.isFile()).map(entry => entry.name).sort();
  for (const name of entries) {
    const kind = category(name);
    if (!kind) continue;
    const bytes = fs.readFileSync(path.join(directory, name));
    const sha256 = digest(bytes);
    const prior = baseline?.files[name];
    const entry = { kind, sha256, bytes: bytes.length };
    files[name] = entry;
    const rule = knownRules.get(name);
    const changed = !prior || sha256 !== prior.sha256;
    if (baseline) {
      if (!prior) changes.added.push(name);
      else if (changed) changes.changed.push(name);
      else changes.unchanged++;
    }
    let bundle;
    try {
      if (rule || baseline && changed) bundle = unpack(bytes);
      if (rule) {
        const anchors = ruleAnchors(bundle, rule.labels);
        if ((sha256 === rule.hash && rule.labels.every(([s, , count]) => anchors[s].length === count)) ||
            anchorsMatch(anchors, prior?.ruleAnchors, rule.labels)) {
          entry.ruleStatus = 'reusable';
          entry.ruleAnchors = anchors;
        } else entry.ruleStatus = 'review';
      }
      if (baseline && changed)
        entry.candidates = kind.endsWith('image') ? imageCandidates(bundle) : sceneCandidates(bundle);
    } catch (error) {
      entry.readError = error.message;
      if (rule) entry.ruleStatus = 'review';
    }
  }
  if (baseline) changes.removed = Object.keys(baseline.files).filter(name => !Object.hasOwn(files, name));
  return { format: schema, capturedAt: new Date().toISOString(), files, ...(baseline ? { changes } : {}) };
}

const [, , mode, suppliedRoot, first, second] = process.argv;
if (!suppliedRoot || !['snapshot', 'compare'].includes(mode))
  throw Error('Usage: node Inventory-UiResources.cjs snapshot <game root> <output.json> | compare <game root> <baseline.json> <output.json>');
const game = fs.realpathSync(suppliedRoot);
const baseline = mode === 'compare' ? JSON.parse(fs.readFileSync(first, 'utf8')) : null;
if (baseline && (baseline.format !== schema || !baseline.files)) throw Error('Unsupported baseline inventory.');
const timestamp = new Date().toISOString().replace(/[:.]/g, '-');
const output = mode === 'snapshot' ? first :
  (second ?? path.join(__dirname, '..', 'output', `ui-resources-${timestamp}.json`));
if (!output) throw Error('Specify an output JSON file.');
const destination = path.resolve(output);
const directory = fs.realpathSync(path.dirname(destination));
const relative = path.relative(game, directory);
if (relative.split(path.sep)[0] !== '..' && !path.isAbsolute(relative))
  throw Error('Write the inventory outside the game directory.');

const result = inventory(game, baseline);
fs.writeFileSync(destination, JSON.stringify(result, null, 2), { flag: 'wx' });
const summary = { files: Object.keys(result.files).length, output: destination };
if (result.changes) {
  const { added, changed, removed, unchanged } = result.changes;
  Object.assign(summary, { added: added.length, changed: changed.length, removed: removed.length, unchanged });
}
summary.reusableRules = Object.values(result.files).filter(file => file.ruleStatus === 'reusable').length;
summary.rulesForReview = Object.values(result.files).filter(file => file.ruleStatus === 'review').length;
console.log(JSON.stringify(summary, null, 2));
