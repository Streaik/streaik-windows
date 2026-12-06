import { deepStrictEqual, ok } from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseConversation } from '../../streaik-web/packages/chat/src/conversationTransfer.ts';

const root = fileURLToPath(new URL('../', import.meta.url));
const source = parseConversation(await readFile(join(root, 'tests/Streaik.Client.Tests/web-conversation.json'), 'utf8'));
const directory = await mkdtemp(join(tmpdir(), 'streaik-web-exchange-'));
try {
  const paths = ['web.json', 'reexported.json', 'windows.json'].map(name => join(directory, name));
  await writeFile(paths[0], JSON.stringify(source, null, 2));
  const result = spawnSync('dotnet', ['run', '--project', 'tests/Streaik.Client.Tests', '--', '--verify-exchange', ...paths],
    { cwd: root, stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`Windows exchange fixture exited with ${result.status}.`);
  deepStrictEqual(parseConversation(await readFile(paths[1], 'utf8')), source);
  const windows = parseConversation(await readFile(paths[2], 'utf8'));
  deepStrictEqual(windows.messages[0].parts, [{ type: 'text', text: 'Hello' }]);
  const reply = windows.messages[1];
  deepStrictEqual(reply.parts, [
    { type: 'reasoning', text: 'Think', state: 'done' },
    { type: 'text', text: 'Responses reply', state: 'done' },
  ]);
  deepStrictEqual(reply.metadata?.usage, { promptTokens: 100, completionTokens: 20, totalTokens: 120 });
  const { cost, ...timing } = reply.metadata.providerMetadata.gateway;
  ok(Math.abs(cost - 0.00018125) < 1e-14);
  deepStrictEqual(timing, { ttft: 1, tps: 40, source: 'direct' });
  ok(windows.metadata?.pinned && windows.metadata?.name === 'Windows example' && windows.messages[0].metadata?.timestamp);
  console.log('Web → Windows → web preserves the complete document; the web importer accepts a Windows Direct reply and its metrics.');
} finally {
  await rm(directory, { recursive: true, force: true });
}
