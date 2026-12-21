import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import formTools from '../../streaik-catalog/metadata/tools/form-schemas.cjs';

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
// Same public links and HTTPS-only policy as the web provider overview.
const providerLinkKeys = ['homepage', 'docs', 'pricing', 'termsOfService', 'privacyPolicy', 'console'];
function publicLinks(urls) {
  return Object.fromEntries(providerLinkKeys.flatMap(key => {
    const value = urls?.[key];
    if (typeof value !== 'string') return [];
    try {
      const url = new URL(value);
      if (url.protocol === 'https:' && !url.username && !url.password) return [[key, url.href]];
    } catch { /* A missing or invalid URL has no footer action. */ }
    return [];
  }));
}

const nativeChatEndpoints = new Set(['/v1/chat/completions', '/v1/responses', '/v1/messages']);
function tokenPricing(id) {
  const file = `pricing/providers/${id}.json`;
  if (!files.has(file)) return;
  const rate = value => typeof value === 'string' && value.trim() ? Number(value) : value;
  const valid = value => Number.isFinite(value) && value >= 0;
  return Object.fromEntries(Object.entries(verified(file)).flatMap(([model, { pricing }]) => {
    const input = rate(pricing?.input), output = rate(pricing?.output);
    if (!model.startsWith(`${id}/`) || !valid(input) || !valid(output)) return [];
    const cacheRead = rate(pricing.input_cache_read), cacheWrite = rate(pricing.input_cache_write);
    return [[model, { input, output, ...(valid(cacheRead) && { cacheRead }), ...(valid(cacheWrite) && { cacheWrite }) }]];
  }));
}
const providers = verified('providers/index.json').map(({ id, file }) => {
  if (!/^[a-z0-9][a-z0-9_-]*$/.test(id) || ids.has(id) || !/^[a-z0-9][a-z0-9_-]*\.json$/.test(file)) {
    throw new Error(`Invalid provider index entry: ${id}`);
  }
  ids.add(id);
  const { name, description, category, providerCountry, inferenceRegions, urls, chatEndpoints, endpoints, apiBaseUrl, headers } = verified(`providers/${file}`);
  if (typeof name !== 'string' || !name.trim()) throw new Error(`Missing provider name: ${id}`);
  let homepageOrigin;
  if (urls?.homepage) {
    try {
      const url = new URL(urls.homepage);
      if (['https:', 'http:'].includes(url.protocol) && !url.username && !url.password) homepageOrigin = url.origin;
    } catch { /* An invalid homepage has no favicon. */ }
  }
  const language = endpoints?.language ?? chatEndpoints;
  const grouped = endpoints?.language === undefined && chatEndpoints !== undefined ? { ...endpoints, language } : endpoints;
  const base = grouped && apiBaseUrl ? apiBaseUrl : undefined;
  const pricing = base && language?.some(endpoint => nativeChatEndpoints.has(endpoint)) ? tokenPricing(id) : undefined;
  const links = publicLinks(urls);
  return { id, name, description, category, country: providerCountry, regions: inferenceRegions, homepageOrigin,
    ...(Object.keys(links).length && { urls: links }),
    headers, apiBaseUrl: base, endpoints: grouped, tokenPricing: pricing };
});

const forms = formTools.registeredForms(verified('form-registrations.json'), [...files.keys()].filter(file => file.startsWith('forms/')), verified);
const snapshot = JSON.stringify({ sourceManifestSha256: sha256(manifest), providers, forms }, null, 2) + '\n';
if (process.argv.includes('--check')) {
  if (snapshot !== readFileSync(output, 'utf8').replace(/\r\n/g, '\n')) throw new Error('The Windows provider directory is out of date.');
} else {
  mkdirSync(new URL('.', output), { recursive: true });
  writeFileSync(output, snapshot);
}
console.log(`Verified ${providers.length} providers against the Streaik catalog manifest.`);
