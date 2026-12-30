import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, writeFileSync, mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { isDeepStrictEqual } from 'node:util'
import { compare, content, day, open, seal, versionPattern } from './manifest.mjs'
import { validateBullets, api, application, bootstrap, coreSources, git, latest, mergeApp, pacRepo, repo, request, rules, site, tag231, url } from './sources.mjs'

const folder = 'docs/public/updates/v1'
const read = path => readFileSync(path, 'utf8')
const json = path => JSON.parse(read(path))
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))

export function updatePages(dir, stable, before) {
  const files = []
  function edit(path, transform) {
    const file = join(dir, 'docs', path)
    const input = read(file)
    const next = transform(input.replaceAll('\r\n', '\n'))
    writeFileSync(file, input.includes('\r\n') ? next.replaceAll('\n', '\r\n') : next)
    files.push('docs/' + path)
  }
  const version = stable.version
  assert.match(version, versionPattern)
  assert(!version.includes('-'))
  function replace(text, pattern, count) {
    let n = 0
    const result = text.replace(pattern, (match, current) => {
      assert(current === version || current === before, 'Unexpected version in website source')
      n++
      return match.replaceAll(current, version)
    })
    assert.equal(n, count, 'Website format changed, inspect manually')
    return result
  }
  for (const [prefix, lang] of [['', 'zh'], ['en/', 'en']]) {
    edit(prefix + 'download.md', text => replace(replace(text,
      /\[`(\d+\.\d+\.\d+)`\]\(https:\/\/github\.com\/netchx\/netch\/releases\/tag\/\1\)/g, 1),
      /https:\/\/github\.com\/netchx\/netch\/releases\/download\/(\d+\.\d+\.\d+)\/Netch-\1-winui-x64-(?:self-contained|framework-dependent)\.7z/g, 2))
    edit(prefix + 'changelog.md', text => {
      const heading = /^## (\d+\.\d+\.\d+)$/m.exec(text)
      assert(heading)
      if (heading[1] === version) return text
      assert.equal(heading[1], before)
      assert(!text.includes('## ' + version + '\n'))
      const notes = stable[lang]
      validateBullets(notes)
      return text.slice(0, heading.index) + `## ${version}\n\n${notes}\n\n` + text.slice(heading.index)
    })
  }
  edit('.vitepress/theme/components/HomePage.vue', text =>
    replace(text, /caption: 'Netch (\d+\.\d+\.\d+) · /g, 2))
  return files
}

export async function verifyRelease(tag, expected, renewal = false) {
  assert.match(tag, versionPattern)
  const commit = git('rev-parse', `refs/tags/${tag}^{commit}`).toString().trim()
  git('merge-base', '--is-ancestor', commit, 'origin/v2')
  if (tag === '2.3.1') {
    assert.equal(commit, tag231)
    expected = bootstrap
  } else {
    git('merge-base', '--is-ancestor', tag231, commit)
    assert.notEqual(commit, tag231)
    if (!renewal) assert.deepEqual(JSON.parse(git('show', commit + ':Netch.Core/Resources/update-keys.json')),
      json('Netch.Core/Resources/update-keys.json'), 'Tag uses different trust roots')
  }
  const release = await api(`repos/${repo}/releases/tags/${tag}`)
  const notes = git('show', commit + ':docs/release-notes/' + tag + '.md').toString()
  return application(release, tag, commit, notes, expected)
}

export async function syncCores(old, tested, daily, query = latest, now = Date.now()) {
  const cores = { ...old?.cores }
  const failures = []
  let verified = 0
  await Promise.all(Object.keys(coreSources).map(async name => {
    const prev = old?.cores[name]
    if (name === 'WinTUN' && !daily && prev) {
      // A skipped daily probe cannot extend an old check across another renewal.
      if (now - Date.parse(prev.checkedAt) >= 14 * day) {
        cores[name] = { ...prev, stale: true }
        failures.push(name)
      }
      return
    }
    try {
      const candidate = await query(name)
      const last = prev?.releases[0]
      if (last) assert(compare(candidate.version, last.version) >= 0)
      if (last?.version === candidate.version) assert.deepEqual(candidate, last)
      assert(tested[name] === candidate.file.sha256, 'Compatibility check missing or failed')
      verified++
      const releases = last?.version === candidate.version ? prev.releases : [candidate, ...prev?.releases ?? []].slice(0, 10)
      cores[name] = { checkedAt: new Date(now).toISOString(), stale: false, releases }
    } catch (e) {
      failures.push(name)
      console.warn('::warning::Cannot verify ' + name + ': ' + e.message)
      if (prev) cores[name] = { ...prev, stale: true }
    }
  }))
  assert(verified > 0, 'No verified upstream core data')
  const previousWinTun = old?.cores.WinTUN
  const refreshWinTun = daily && previousWinTun && !cores.WinTUN.stale &&
    now - Date.parse(previousWinTun.checkedAt) >= 10 * day
  const unchanged = old && !refreshWinTun && Object.keys(coreSources).every(name =>
    cores[name]?.stale === old.cores[name]?.stale && isDeepStrictEqual(cores[name]?.releases, old.cores[name]?.releases))
  return { body: unchanged ? { cores: old.cores } : { cores }, refreshed: { cores }, failures }
}

async function latestRules() {
  return rules(await api('repos/' + pacRepo + '/releases/latest'), 'origin/v2')
}

export async function generate(type, previous, { tag, expected, tested, daily, pem, roots, query, readRules = latestRules }) {
  const doc = previous && open(type, previous, roots, Date.now(), true)
  const old = doc && content(doc)
  const renew = !doc || Date.parse(doc.expiresAt) - Date.now() <= (type === 'update' ? 21 : 4) * day
  let body, failures = []
  if (type === 'update') {
    body = old
    if (tag) body = mergeApp(old, await verifyRelease(tag, expected))
    assert(body, 'Bootstrap 2.3.1 before scheduled renewal')
    if (renew || tag) {
      for (const item of [body.stable, body.prerelease].filter(item => item && item.tag !== tag))
        assert.deepEqual(await verifyRelease(item.tag, [item.selfContained, item.frameworkDependent], true), item)
    }
  } else if (type === 'rules') {
    body = await readRules()
    if (old) {
      git('merge-base', '--is-ancestor', old.commit, body.commit)
      assert(body.pacTag >= old.pacTag)
      if (body.pacTag === old.pacTag) assert.deepEqual(body.pac, old.pac)
    }
  } else {
    const result = await syncCores(old, tested, daily, query)
    body = renew ? result.refreshed : result.body
    failures = result.failures
  }
  const envelope = seal(type, body, previous, pem, roots)
  if (type !== 'update') return { envelope, failures }
  return { envelope, failures, stable: body.stable, before: old?.stable.version ?? '2.3.1' }
}

function websiteGit(token) {
  const env = { PATH: process.env.PATH, HOME: process.env.HOME, GIT_TERMINAL_PROMPT: '0',
    GIT_CONFIG_COUNT: '1', GIT_CONFIG_KEY_0: 'http.https://github.com/.extraheader',
    GIT_CONFIG_VALUE_0: 'AUTHORIZATION: basic ' + Buffer.from('x-access-token:' + token).toString('base64') }
  return (...args) => execFileSync('git', args, { env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
}

export async function publish(type, tag, expected, tested, daily, pem, token) {
  assert(['update', 'cores', 'rules'].includes(type))
  assert(token && pem, 'Missing environment credentials')
  assert.equal((await api('user', token)).login, 'netchx-org')
  return syncWebsite(type, tag, websiteGit(token),
    previous => generate(type, previous, { tag, expected, tested, daily, pem }))
}

// Always regenerate from the winning HEAD after a non-fast-forward. Never replay
// signed output computed before a concurrent channel or upstream change.
export async function syncWebsite(type, tag, remote, build) {
  const path = folder + '/' + type + '.json'
  for (let attempt = 0; attempt < 4; attempt++) {
    const dir = mkdtempSync(join(tmpdir(), 'netch-pages-'))
    remote('clone', '-q', '--single-branch', '-b', 'main', 'https://github.com/' + site + '.git', dir)
    const run = (...args) => remote('-C', dir, ...args)
    assert(!run('ls-files', '-s', 'docs').split('\n').some(line => line.startsWith('120000')), 'Symlink in docs')
    const file = join(dir, path)
    const previous = existsSync(file) ? json(file) : null
    if (!previous) assert(!run('log', '-1', '--format=%H', '--', path), 'Missing existing manifest')
    const { envelope, stable, before, failures } = await build(previous)
    const files = [path]
    if (stable && tag && !tag.includes('-')) files.push(...updatePages(dir, stable, before))
    mkdirSync(join(dir, folder), { recursive: true })
    writeFileSync(file, JSON.stringify(envelope) + '\n')
    run('add', '--', ...files)
    const changed = !!run('diff', '--cached', '--name-only')
    if (changed) {
      const identity = ['-c', 'user.name=Netch', '-c', 'user.email=netchx@proton.me']
      for (const role of ['GIT_AUTHOR_IDENT', 'GIT_COMMITTER_IDENT'])
        assert(run(...identity, 'var', role).startsWith('Netch <netchx@proton.me> '))
      run(...identity, 'commit', '-m', 'Sync signed Netch ' + type + ' metadata')
      try { run('push', 'origin', 'HEAD:main') }
      catch (e) {
        if (attempt === 3 || run('ls-remote', 'origin', 'refs/heads/main').split(/\s/)[0] === run('rev-parse', 'HEAD^')) throw e
        continue
      }
    }
    return { head: changed ? run('rev-parse', 'HEAD') : null, envelope, failures }
  }
}

// A manual retry can recover one feed without hiding another feed's failure.
export async function checkSchedule(get = api, now = Date.now()) {
  const actions = 'repos/' + repo + '/actions/'
  const workflow = actions + 'workflows/metadata.yml'
  assert.equal((await get(workflow)).state, 'active', 'Metadata schedule disabled')
  const runs = await get(workflow + '/runs?branch=v2&status=completed&per_page=100')
  const recent = runs.workflow_runs.filter(run => now - Date.parse(run.created_at) < day)
  assert(recent.some(run => run.event === 'schedule'), 'No completed schedule in 24 hours')
  const pending = new Set(['update', 'cores', 'rules'])
  for (const run of recent) {
    const { jobs } = await get(actions + 'runs/' + run.id + '/jobs')
    for (const { name, conclusion } of jobs) {
      if (!pending.has(name) || conclusion === 'skipped') continue
      assert.equal(conclusion, 'success', 'Latest ' + name + ' sync failed in run ' + run.id)
      pending.delete(name)
    }
    if (!pending.size) return
  }
  assert.fail('Missing recent sync: ' + [...pending].join(', '))
}

export async function verifyOnline(type, expected, token, head) {
  const wanted = open(type, expected)
  for (let attempt = 0; attempt < 40; attempt++) {
    try {
      const online = await (await request(`${url}/updates/v1/${type}.json`)).json()
      const current = open(type, online)
      assert(current.revision >= wanted.revision)
      if (current.revision === wanted.revision) assert.equal(online.payload, expected.payload)
      const raw = await (await request('https://raw.githubusercontent.com/' + site + '/main/' + folder + '/' + type + '.json')).json()
      open(type, raw)
      assert.equal(raw.payload, online.payload)
      if (type === 'update') {
        for (const path of ['/', '/en/', '/download.html', '/en/download.html', '/changelog.html', '/en/changelog.html']) {
          const html = await (await request(url + path)).text()
          assert(html.includes(current.stable.version), 'Missing version on ' + path)
          if (path.endsWith('download.html')) {
            for (const file of [current.stable.selfContained, current.stable.frameworkDependent])
              assert(html.includes('/download/' + current.stable.version + '/' + file.name), 'Incorrect package link')
          }
        }
      }
      if (head) {
        const runs = await api(`repos/${site}/actions/workflows/pages.yml/runs?branch=main&status=success&per_page=10`, token)
        let deployed = false
        for (const run of runs.workflow_runs) {
          if (run.head_sha === head || (await api(`repos/${site}/compare/${head}...${run.head_sha}`, token)).status === 'ahead') {
            console.log('Verified Pages deployment ' + run.html_url)
            deployed = true
            break
          }
        }
        assert(deployed, 'Waiting for Pages')
      }
      return
    } catch (e) {
      if (attempt === 39) throw e
      await sleep(15000)
    }
  }
}


// Retrying Publish must reuse the exact original pair and never replace an asset.
export async function publishPair(tag, notes, expected, prefix, find, gh) {
  let release = await find()
  if (!release) {
    gh('create', tag, '--draft', '--verify-tag', '--title', tag, '--notes-file', prefix + 'release-notes.md',
      '--prerelease=' + tag.includes('-'))
    release = await find()
  }
  assert.equal(release.tag_name, tag)
  assert.equal(release.body.replaceAll('\r\n', '\n').trim(), notes)
  assert.equal(release.prerelease, tag.includes('-'))
  if (release.draft) {
    for (const existing of release.assets) {
      const file = expected.find(f => f.name === existing.name)
      assert(file && existing.state === 'uploaded' && existing.digest === 'sha256:' + file.sha256 && existing.size === file.size)
    }
    for (const file of expected) {
      if (!release.assets.some(a => a.name === file.name)) gh('upload', tag, prefix + file.name)
    }
    release = await find()
    assert(release.draft && release.assets.length === 2)
    for (const file of expected) {
      const asset = release.assets.find(a => a.name === file.name)
      assert(asset?.state === 'uploaded' && asset.size === file.size && asset.digest === 'sha256:' + file.sha256)
    }
    gh('edit', tag, '--draft=false', '--latest=' + !tag.includes('-'))
  }
}
