import { test } from 'node:test'
import assert from 'node:assert/strict'
import { generateKeyPairSync } from 'node:crypto'
import { writeFileSync, readFileSync, mkdirSync, mkdtempSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'
import { open, seal, preflight, day } from './manifest.mjs'
import { coreSources, git, mergeApp, releaseNotes } from './sources.mjs'
import { checkSchedule, generate, syncWebsite, syncCores, updatePages, publishPair } from './sync.mjs'

const pair = () => generateKeyPairSync('ec', { namedCurve: 'prime256v1' })
const encode = key => key.publicKey.export({ type: 'spki', format: 'der' }).toString('base64')
const pem = key => key.privateKey.export({ type: 'pkcs8', format: 'pem' })
const app = pair(), spare = pair(), cores = pair()
const roots = { update: { main: encode(app), spare: encode(spare) }, components: { main: encode(cores) } }
const body = { stable: { tag: '2.3.1', version: '2.3.1' } }

test('sign exact bytes, preserve payload, rotate only within scope and renew', () => {
  const now = Date.now()
  assert.throws(() => preflight({ update: {}, components: {} }))
  assert.throws(() => preflight({ ...roots, components: roots.update }))
  const envelope = seal('update', body, null, pem(app), roots, now)
  assert.equal(Buffer.from(envelope.signature, 'base64').length, 64)
  assert.equal(seal('update', body, envelope, pem(app), roots, now), envelope)
  assert.throws(() => open('cores', envelope, roots))
  assert.throws(() => open('update', { ...envelope, payload: 'e30=' }, roots))
  assert.throws(() => seal('update', body, envelope, pem(cores), roots))
  const rotated = seal('update', body, envelope, pem(spare), roots, now)
  assert.equal(rotated.keyId, 'spare')
  assert.equal(open('update', rotated, roots).revision, 2)
  const later = now + 80 * day
  assert.equal(open('update', seal('update', body, rotated, pem(spare), roots, later), roots, later).revision, 3)
  assert.throws(() => open('update', envelope, roots, now + 90 * day))
})

test('stable and preview advance independently, same-version mutation is blocked', () => {
  const preview = { tag: '2.4.0-beta2', version: '2.4.0-beta2' }
  const channels = mergeApp(body, preview)
  assert.equal(channels.stable, body.stable)
  assert.equal(mergeApp(channels, { tag: '2.3.2', version: '2.3.2' }).prerelease, preview)
  assert.throws(() => mergeApp(channels, { ...preview, version: '2.4.0-beta1' }))
  assert.throws(() => mergeApp(channels, { ...body.stable, commit: 'changed' }))
})

test('concurrent website edit requires rebuilding from the new revision', async () => {
  let pushes = 0
  const seen = []
  function remote(...args) {
    if (args[0] === 'clone') {
      const dir = join(args.at(-1), 'docs/public/updates/v1')
      mkdirSync(dir, { recursive: true })
      writeFileSync(join(dir, 'rules.json'), JSON.stringify({ revision: pushes + 1 }))
      return
    }
    if (args.includes('var')) return 'Netch <netchx@proton.me> 123 +0000'
    switch (args[2]) {
      case 'diff': return 'rules.json'
      case 'push':
        if (++pushes === 1) throw new Error('non-fast-forward')
        assert.equal(args.at(-1), 'HEAD:main')
        return
      case 'ls-remote': return 'new\trefs/heads/main'
      case 'rev-parse': return args[3] === 'HEAD^' ? 'old' : 'final'
      default: return ''
    }
  }
  const result = await syncWebsite('rules', '', remote, previous => {
    seen.push(previous.revision)
    return { envelope: { revision: previous.revision + 1 }, failures: [] }
  })
  assert.deepEqual(seen, [1, 2])
  assert.equal(result.envelope.revision, 3)
  assert.equal(result.head, 'final')
})

test('website preserves existing notes and rejects unsafe Markdown', () => {
  const dir = mkdtempSync(join(tmpdir(), 'site-test-'))
  const home = join(dir, 'docs/.vitepress/theme/components')
  mkdirSync(home, { recursive: true })
  writeFileSync(join(home, 'HomePage.vue'), "caption: 'Netch 2.3.1 · zh'\ncaption: 'Netch 2.3.1 · en'")
  for (const folder of ['docs', 'docs/en']) {
    mkdirSync(join(dir, folder), { recursive: true })
    writeFileSync(join(dir, folder, 'download.md'), '[`2.3.1`](https://github.com/netchx/netch/releases/tag/2.3.1)' +
      ['self-contained', 'framework-dependent'].map(kind =>
        'https://github.com/netchx/netch/releases/download/2.3.1/Netch-2.3.1-winui-x64-' + kind + '.7z').join(' '))
    writeFileSync(join(dir, folder, 'changelog.md'), '## 2.3.1\n\nmanual\n')
  }
  const next = { version: '2.3.2', zh: '- 修复', en: '- Fixed' }
  assert.throws(() => updatePages(dir, { ...next, zh: '- {{ script }}' }, '2.3.1'))
  updatePages(dir, next, '2.3.1')
  updatePages(dir, next, '2.3.1')
  assert.equal(readFileSync(join(dir, 'docs/changelog.md'), 'utf8'), '## 2.3.2\n\n- 修复\n\n## 2.3.1\n\nmanual\n')
})

test('one untested core cannot replace a recommendation or stop others', async () => {
  const core = { version: '1.0.0', file: { sha256: 'a' } }
  const old = { cores: Object.fromEntries(['sing-box', 'WinTUN', 'Mihomo', 'Xray-core', 'tun2socks', 'pcap2socks']
    .map(name => [name, { checkedAt: new Date().toISOString(), stale: false, releases: [core] }])) }
  const result = await syncCores(old, { Mihomo: 'b', pcap2socks: 'a', tun2socks: 'a', 'Xray-core': 'a' }, false, name => {
    assert.notEqual(name, 'WinTUN')
    return ['Mihomo', 'sing-box'].includes(name) ? { version: '1.1.0', file: { sha256: 'b' } } : core
  })
  assert.deepEqual(result.failures, ['sing-box'])
  assert(result.body.cores['sing-box'].stale)
  assert.equal(result.body.cores['sing-box'].releases[0], core)
  assert.equal(result.body.cores.Mihomo.releases.length, 2)
})

test('partial draft resumes from the original pair without overwriting published assets', async () => {
  const files = ['self', 'framework'].map(name => ({ name, size: 42, sha256: name.repeat(8) }))
  const assets = files.map(f => ({ ...f, digest: 'sha256:' + f.sha256, state: 'uploaded' }))
  const release = { tag_name: '2.4.0', draft: true, prerelease: false, body: 'notes', assets: [assets[0]] }
  const commands = []
  const run = () => publishPair(release.tag_name, 'notes', files, 'packages/', async () => release, (...args) => {
    commands.push(args)
    if (args[0] === 'upload') release.assets.push(assets[1])
    if (args[0] === 'edit') release.draft = false
  })
  await run()
  await run()
  assert.deepEqual(commands, [['upload', '2.4.0', 'packages/framework'], ['edit', '2.4.0', '--draft=false', '--latest=true']])
  release.draft = true
  release.assets = [{ ...assets[0], digest: 'sha256:changed' }]
  await assert.rejects(run)
  assert.equal(commands.length, 2)
})

test('scheduled runs reuse existing component feeds and advance only changed data', async () => {
  const commit = git('rev-parse', 'HEAD').toString().trim()
  let pacTag = '202612290344'
  const options = {
    pem: pem(cores), roots, daily: true,
    tested: Object.fromEntries(Object.keys(coreSources).map(name => [name, name])),
    query: name => ({ version: '1.0.0', file: { sha256: name } }),
    readRules: () => ({ commit, pacTag, pac: [] })
  }
  for (const type of ['cores', 'rules']) {
    const initial = await generate(type, null, options)
    const again = await generate(type, initial.envelope, { ...options, daily: false })
    assert.equal(again.envelope, initial.envelope)
    assert.deepEqual(again.failures, [])
    assert.equal(again.stable, undefined)
    if (type === 'rules') {
      pacTag = '202612300344'
      const next = await generate(type, again.envelope, options)
      assert.equal(open(type, next.envelope, roots).revision, 2)
    }
  }
})

test('stable notes must be publishable before creating the release', () => {
  const notes = readFileSync('docs/release-notes/2.3.1.md', 'utf8')
  assert(releaseNotes(notes, '2.3.1').zh.startsWith('- '))
  assert.throws(() => releaseNotes('## English Changelog\\n- Missing Chinese', '2.4.0'))
  assert.throws(() => releaseNotes(notes.trim() + '\\n- {{ template }}', '2.4.0'))
})

test('skipped WinTUN probe cannot invalidate the entire core feed on renewal', async () => {
  const now = Date.now()
  const candidate = { version: '1.0.0', file: { sha256: 'a' } }
  const tested = Object.fromEntries(Object.keys(coreSources).map(name => [name, 'a']))
  const old = await syncCores(null, tested, true, () => candidate, now - 15 * day)
  const daily = await syncCores(old.body, tested, true, () => candidate, now)
  assert.equal(daily.body.cores.WinTUN.checkedAt, new Date(now).toISOString())
  const next = await syncCores(old.body, tested, false, () => candidate, now)
  assert.equal(next.body.cores.WinTUN.stale, true)
  assert.equal(next.body.cores.WinTUN.checkedAt, old.body.cores.WinTUN.checkedAt)
  assert.deepEqual(next.failures, ['WinTUN'])
})

test('monitor flags failed schedules and checks each retried feed independently', async () => {
  const now = Date.now()
  const runs = [{ id: 1, event: 'schedule', created_at: new Date(now).toISOString() }]
  const jobs = [{ name: 'update', conclusion: 'success' }, { name: 'rules', conclusion: 'failure' },
    { name: 'cores', conclusion: 'failure' }]
  const retried = [{ name: 'rules', conclusion: 'success' }, { name: 'cores', conclusion: 'skipped' }]
  const get = async path => path.endsWith('metadata.yml') ? { state: 'active' } : path.endsWith('/jobs')
    ? { jobs: path.endsWith('/1/jobs') ? jobs : retried } : { workflow_runs: runs }
  await assert.rejects(checkSchedule(get, now), /rules sync failed/)
  runs.unshift({ id: 2, event: 'workflow_dispatch', created_at: new Date(now).toISOString() })
  await assert.rejects(checkSchedule(get, now), /cores sync failed/)
  retried[1].conclusion = 'success'
  await checkSchedule(get, now)
  await assert.rejects(checkSchedule(get, now + day), /No completed schedule/)
})
