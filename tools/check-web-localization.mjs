import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

// Optional maintenance check. Windows builds and tests don't depend on a web checkout.
const web = pathToFileURL(`${resolve(process.argv[2] ?? '../streaik-web')}/`);
const dictionaries = await Promise.all(['chat', 'samples', 'agents'].map(async name => {
  const module = await import(new URL(`packages/chat/src/locales/${name}.ts`, web));
  return module[`${name === 'samples' ? 'sample' : name === 'agents' ? 'agent' : name}Messages`];
}));
const messages = Object.assign({}, ...dictionaries);
const decode = text => text.replace(/&(amp|lt|gt|quot|apos);/g, (_, entity) =>
  ({ amp: '&', lt: '<', gt: '>', quot: '"', apos: "'" })[entity]);
const readCatalog = async locale => new Map([...(
  await readFile(new URL(`../src/Streaik.Windows/Strings/${locale}/Ui.resw`, import.meta.url), 'utf8')
).matchAll(/<data name="([^"]+)"[^>]*>\s*<value>([\s\S]*?)<\/value>(?:\s*<comment>Web: ([\s\S]*?)<\/comment>)?/g)]
  .map(([, key, value, webKey]) => [key, { value: decode(value), webKey: webKey && decode(webKey) }]));
const [en, nl, es] = await Promise.all(['en-US', 'nl', 'es'].map(readCatalog));
let checked = 0;
for (const [key, { value, webKey }] of en) {
  if (!webKey) continue;
  assert.ok(Object.hasOwn(messages, webKey), `${key}: missing web key: ${webKey}`);
  const english = ({ Decision_card: 'Decision', Decisions_settings: 'Decisions' })[webKey] ?? webKey;
  const fields = [...new Set([...english.matchAll(/\{\{([^}]+)\}\}/g)].map(match => match[1]))];
  const [expectedEn, expectedNl, expectedEs] = [english, ...messages[webKey]].map(text =>
    text.replace(/\{\{([^}]+)\}\}/g, (_, field) => `{${fields.indexOf(field)}}`));
  // Compare copy and order, but allow .NET-specific numeric/date format specifiers.
  const comparable = text => text.replace(/\{(\d+)(?:[:,][^}]*)?\}/g, '{$1}');
  assert.equal(comparable(value), expectedEn, `${key}: English differs from web`);
  assert.equal(comparable(nl.get(key).value), expectedNl, `${key}: Dutch differs from web`);
  assert.equal(comparable(es.get(key).value), expectedEs, `${key}: Spanish differs from web`);
  checked++;
}
console.log(`Verified ${checked} shared Windows strings against the web dictionaries.`);
