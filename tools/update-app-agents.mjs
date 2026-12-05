import { readFile, writeFile } from 'node:fs/promises';
import { appAgents } from '../../streaik-web/samples/shared/appAgents.ts';

const destination = new URL('../samples/shared/app-agents.json', import.meta.url);
const snapshot = JSON.stringify(appAgents, null, 2) + '\n';
if (process.argv.includes('--check')) {
  if ((await readFile(destination, 'utf8')).replaceAll('\r\n', '\n') !== snapshot) {
    throw new Error('The Windows sample catalog differs from the web defaults. Run node tools/update-app-agents.mjs.');
  }
  console.log(`Verified ${appAgents.roles.length} app-agent roles against Streaik web.`);
} else {
  await writeFile(destination, snapshot);
}
