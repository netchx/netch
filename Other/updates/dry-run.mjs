// Offline only. Input is a directory of previously captured public Release responses.
// No production credentials, website checkout writes or persistent private keys.
import assert from 'node:assert/strict'
import { generateKeyPairSync } from 'node:crypto'
import { cpSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { open, seal, day, preflight } from './manifest.mjs'
import { application, bootstrap, core, coreSources, git, mergeApp, rules, tag231, wintun } from './sources.mjs'
import { syncCores, updatePages } from './sync.mjs'

const [fixtures, website, output] = process.argv.slice(2)
assert(fixtures && website && output, 'Usage: node Other/updates/dry-run.mjs <captures> <website> <new-output>')
mkdirSync(output)
const read = name => readFileSync(join(fixtures, 'netch-' + name), 'utf8')
const release = name => JSON.parse(read(name + '-public.json'))
const privateKeys = {}, roots = {}
for (const name of ['update', 'components']) {
  const pair = generateKeyPairSync('ec', { namedCurve: 'prime256v1' })
  privateKeys[name] = pair.privateKey.export({ format: 'pem', type: 'pkcs8' })
  roots[name] = { local: pair.publicKey.export({ format: 'der', type: 'spki' }).toString('base64') }
}
assert.throws(() => preflight({ update: roots.update, components: roots.update }))
const source = release('231')
const notes = git('show', tag231 + ':docs/release-notes/2.3.1.md').toString()
const app = application(source, '2.3.1', tag231, notes, bootstrap)
assert.throws(() => application({ ...source, assets: source.assets.slice(1) }, app.tag, tag231, notes, bootstrap))
const changed = structuredClone(source)
changed.assets[0].size++
assert.throws(() => application(changed, app.tag, tag231, notes, bootstrap))
const update = mergeApp(null, app)
assert.throws(() => mergeApp(update, { ...app, version: '2.3.0' }))
assert.throws(() => mergeApp(update, { ...app, selfContained: { ...app.selfContained, size: 10 } }))
assert.equal(mergeApp(update, { ...app, version: '2.4.0-beta1', tag: '2.4.0-beta1' }).stable, app)
const modeData = rules(release('v2ray-rules-dat'))
const query = name => name === 'WinTUN'
  ? wintun(read('wintun-public.html'), new Headers(JSON.parse(read('winheaders.json'))))
  : core(name, release(coreSources[name][0].split('/')[1]))
const tested = Object.fromEntries(Object.keys(coreSources).map(name => [name, query(name).file.sha256]))
// Simulated compatibility receipts. This test does not execute upstream programs.
const initial = await syncCores(null, tested, true, query)
assert.equal(initial.failures.length, 0)
const again = await syncCores(initial.body, tested, true, query)
assert.deepEqual(again.body, initial.body)
const isolated = await syncCores(initial.body, tested, true, name => {
  if (name === 'Mihomo') throw new Error('simulated outage')
  return query(name)
})
assert.deepEqual(isolated.failures, ['Mihomo'])
assert.deepEqual(isolated.body.cores.Mihomo.releases, initial.body.cores.Mihomo.releases)
assert(isolated.body.cores.Mihomo.stale && !isolated.body.cores['sing-box'].stale)
const now = Date.now()
for (const [type, body] of Object.entries({ update, cores: initial.body, rules: modeData })) {
  const pem = privateKeys[type === 'update' ? 'update' : 'components']
  const envelope = seal(type, body, null, pem, roots, now)
  assert.equal(seal(type, body, envelope, pem, roots, now), envelope)
  assert.throws(() => open(type, { ...envelope, payload: 'e30=' }, roots))
  const later = now + (type === 'update' ? 75 : 11) * day
  const renewed = seal(type, body, envelope, pem, roots, later)
  assert.equal(open(type, renewed, roots, later).revision, 2)
  writeFileSync(join(output, type + '.json'), JSON.stringify(envelope))
}
writeFileSync(join(output, 'public.json'), JSON.stringify(roots))
const files = ['download.md', 'en/download.md', 'changelog.md', 'en/changelog.md', '.vitepress/theme/components/HomePage.vue']
for (const file of files) cpSync(join(website, 'docs', file), join(output, 'docs', file))
updatePages(output, app, app.version)
const future = { ...app, version: '2.3.2' }
assert.throws(() => updatePages(output, { ...future, zh: '- {{ unsafe }}' }, app.version))
updatePages(output, future, app.version)
const log = join(output, 'docs/changelog.md')
const first = readFileSync(log, 'utf8')
writeFileSync(log, first + '\nmanual edit\n')
updatePages(output, future, app.version)
assert.equal(readFileSync(log, 'utf8'), first + '\nmanual edit\n')
console.log('Offline OK: 2.3.1, %d cores, %d modes, %d PAC assets', Object.keys(tested).length, modeData.modes.length, modeData.pac.length)
