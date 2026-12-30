import { execFileSync } from 'node:child_process'
import assert from 'node:assert/strict'
import { appendFileSync, readFileSync, statSync } from 'node:fs'
import { compare, keys, open, preflight, versionPattern } from './manifest.mjs'
import { releaseNotes, api, coreSources, git, latest, repo, request, sha256, url } from './sources.mjs'
import { checkSchedule, publish, publishPair, verifyOnline, verifyRelease } from './sync.mjs'

const env = process.env
const [command, input] = process.argv.slice(2)
const tag = env.RELEASE_TAG || ''
const output = (key, value) => appendFileSync(env.GITHUB_OUTPUT, key + '=' + value + '\n')
const online = async type => (await request(url + '/updates/v1/' + type + '.json')).json()

async function confirmBuild(tag, runId) {
  assert.match(tag, versionPattern)
  assert.match(runId, /^\d+$/)
  const path = 'repos/' + repo + '/actions/runs/' + runId
  const run = await api(path)
  assert.equal(run.path, '.github/workflows/release.yml')
  assert(['push', 'workflow_dispatch'].includes(run.event))
  assert.equal(run.repository.full_name.toLowerCase(), repo)
  assert(run.head_branch === tag || run.head_branch === 'v2')
  git('merge-base', '--is-ancestor', run.head_sha, 'origin/v2')
  const { jobs } = await api(path + '/jobs?filter=all&per_page=100')
  assert(jobs.some(job => job.name === 'Publish' && job.conclusion === 'success' &&
    job.steps.some(step => step.name === 'Verify uploaded pair' && step.conclusion === 'success')))
  const { artifacts } = await api(path + '/artifacts')
  const prefix = 'verified_' + tag + '_'
  const receipt = artifacts.filter(a => a.name.startsWith(prefix))
  assert.equal(receipt.length, 1, 'Missing or conflicting build receipt')
  const [sc, scSize, fd, fdSize, commit] = receipt[0].name.slice(prefix.length).split('_')
  assert.equal(commit, git('rev-parse', 'refs/tags/' + tag + '^{commit}').toString().trim())
  return ['self-contained', 'framework-dependent'].map((kind, i) => ({
    name: `Netch-${tag}-winui-x64-${kind}.7z`, size: Number(i ? fdSize : scSize), sha256: i ? fd : sc
  }))
}

if (command === 'publish' || command === 'sync') {
  assert.equal(env.GITHUB_ACTIONS, 'true', 'Production writes require GitHub Actions')
  assert.equal(env.GITHUB_REPOSITORY.toLowerCase(), repo)
  assert(env.GITHUB_REF === 'refs/heads/v2' ||
    (env.GITHUB_REF === 'refs/tags/' + tag && env.GITHUB_REF_PROTECTED === 'true'))
}

switch (command) {
  case 'preflight':
    preflight()
    assert.match(tag, versionPattern)
    assert.equal(git('rev-parse', 'HEAD').toString().trim(), git('rev-parse', 'refs/tags/' + tag + '^{commit}').toString().trim())
    git('merge-base', '--is-ancestor', 'HEAD', 'origin/v2')
    releaseNotes(readFileSync('docs/release-notes/' + tag + '.md', 'utf8'), tag)
    assert.deepEqual(keys, JSON.parse(git('show', 'origin/v2:Netch.Core/Resources/update-keys.json')))
    for (const type of ['update', 'cores', 'rules']) {
      const doc = open(type, await online(type))
      if (type === 'update') {
        const previous = tag.includes('-') ? doc.prerelease : doc.stable
        if (previous) assert(compare(tag, previous.version) > 0, 'Tag does not advance this channel')
      }
    }
    {
      const result = await fetch(`https://api.github.com/repos/${repo}/releases/tags/${tag}`,
        { headers: { Authorization: 'Bearer ' + env.GH_TOKEN } })
      assert.equal(result.status, 404, 'Release exists or status unknown. Retry metadata only.')
    }
    break
  case 'record':
  case 'publish': {
    assert.match(tag, versionPattern)
    const prefix = command === 'publish' ? 'packages/' : ''
    const expected = ['self-contained', 'framework-dependent'].map(kind => {
      const name = `Netch-${tag}-winui-x64-${kind}.7z`
      return { name, sha256: sha256(readFileSync(prefix + name)), size: statSync(prefix + name).size }
    })
    const commit = git('rev-parse', 'refs/tags/' + tag + '^{commit}').toString().trim()
    const receipt = [tag, ...expected.flatMap(f => [f.sha256, f.size]), commit].join('_')
    if (command === 'record') {
      assert.equal(git('rev-parse', 'HEAD').toString().trim(), commit)
      output('receipt', receipt)
      break
    }
    preflight()
    assert.equal(env.RECEIPT, receipt)
    git('merge-base', '--is-ancestor', commit, 'origin/v2')
    assert.deepEqual(JSON.parse(git('show', commit + ':Netch.Core/Resources/update-keys.json')), keys)
    const current = open('update', await online('update'))
    const previous = tag.includes('-') ? current.prerelease : current.stable
    if (previous) assert(compare(tag, previous.version) > 0, 'Retry metadata instead of publishing a historical tag')
    const notes = readFileSync(prefix + 'release-notes.md', 'utf8').replaceAll('\r\n', '\n').trim()
    const source = git('show', commit + ':docs/release-notes/' + tag + '.md').toString().replaceAll('\r\n', '\n').trim()
    releaseNotes(source, tag)
    assert(notes.startsWith(source + '\n'))
    const gh = (...args) => execFileSync('gh', ['release', ...args, '--repo', repo], { stdio: 'inherit' })
    const find = async () => (await api('repos/' + repo + '/releases?per_page=100')).find(r => r.tag_name === tag)
    await publishPair(tag, notes, expected, prefix, find, gh)
    await verifyRelease(tag, expected)
    break
  }
  case 'probe': {
    assert(Object.hasOwn(coreSources, input))
    const release = await latest(input)
    const { name, size, sha256 } = release.file
    const address = input === 'WinTUN' ? 'https://www.wintun.net/builds/' + name :
      `https://github.com/${release.repo}/releases/download/${release.tag}/${name}`
    console.log(JSON.stringify({ address, size, sha256, version: release.version }))
    break
  }
  case 'sync': {
    preflight()
    const expected = input === 'update' && tag && tag !== '2.3.1' ? await confirmBuild(tag, env.BUILD_RUN) : null
    const tested = Object.fromEntries(Object.keys(coreSources).map(name => [name, env[name.replaceAll('-', '_')]]))
    const { head, envelope, failures } = await publish(input, tag, expected, tested, env.DAILY === 'true',
      env.SIGNING_KEY, env.NETCH_WEBSITE_TOKEN)
    console.log(head ? 'Website commit ' + head : 'Website metadata unchanged')
    await verifyOnline(input, envelope, env.NETCH_WEBSITE_TOKEN, head)
    assert(!failures.length, 'Retry failed components: ' + failures.join(', '))
    break
  }
  case 'monitor':
    await checkSchedule()
    for (const type of ['update', 'cores', 'rules']) {
      const doc = open(type, await online(type))
      assert(Date.parse(doc.expiresAt) - Date.now() > 3 * 86400000, type + ' expires soon')
      if (doc.cores) for (const name of Object.keys(coreSources)) assert(doc.cores[name] && !doc.cores[name].stale, name)
    }
    break
  default: throw new Error('Unknown command')
}
