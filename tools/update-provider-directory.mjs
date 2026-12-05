import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';

// Only used to refresh the checked-in snapshot. Windows builds need neither Node nor a sibling repo.
const source = new URL('../../streaik-catalog/metadata/', import.meta.url);
const output = new URL('../src/Streaik.Client/Data/provider-directory.json', import.meta.url);
const read = file => readFileSync(new URL(file, source), 'utf8').replace(/\r\n/g, '\n');
const sha256 = text => createHash('sha256').update(text).digest('hex');
const manifest = read('index.json');
const files = new Map(JSON.parse(manifest).files.map(({ file, sha256 }) => [file, sha256]));

function verified(file) {
  const content = read(file);
  if (sha256(content) !== files.get(file)) throw new Error(`Catalog manifest does not match ${file}.`);
  return JSON.parse(content);
}

const ids = new Set();
const providers = verified('providers/index.json').map(({ id, file }) => {
  if (!/^[a-z0-9][a-z0-9_-]*$/.test(id) || ids.has(id) || !/^[a-z0-9][a-z0-9_-]*\.json$/.test(file)) {
    throw new Error(`Invalid provider index entry: ${id}`);
  }
  ids.add(id);
  const { name, description, category, providerCountry, inferenceRegions, urls } = verified(`providers/${file}`);
  if (typeof name !== 'string' || !name.trim()) throw new Error(`Missing provider name: ${id}`);
  let homepageOrigin;
  if (urls?.homepage) {
    try {
      const url = new URL(urls.homepage);
      if (['https:', 'http:'].includes(url.protocol) && !url.username && !url.password) homepageOrigin = url.origin;
    } catch { /* An invalid homepage has no favicon. */ }
  }
  return { id, name, description, category, country: providerCountry, regions: inferenceRegions, homepageOrigin };
});

const snapshot = JSON.stringify({ sourceManifestSha256: sha256(manifest), providers }, null, 2) + '\n';
if (process.argv.includes('--check')) {
  if (snapshot !== readFileSync(output, 'utf8').replace(/\r\n/g, '\n')) throw new Error('The Windows provider directory is out of date.');
} else {
  mkdirSync(new URL('.', output), { recursive: true });
  writeFileSync(output, snapshot);
}
console.log(`Verified ${providers.length} providers against the Streaik catalog manifest.`);
