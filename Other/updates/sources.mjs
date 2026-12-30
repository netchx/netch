import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { compare, versionPattern } from './manifest.mjs'

export const git = (...args) => execFileSync('git', args, { maxBuffer: 16 * 1024 * 1024 })
export const sha256 = bytes => createHash('sha256').update(bytes).digest('hex')
export const repo = 'netchx/netch'
export const pacRepo = 'Loyalsoldier/v2ray-rules-dat'
export const site = 'netchx/NetchX.github.io'
export const url = 'https://netchx.github.io'
export const modes = 'Storage/mode-v2'
export const tag231 = '062d88ebf3a256601969d8e6e56fe90566c4c714'
export const bootstrap = [
  { name: 'Netch-2.3.1-winui-x64-self-contained.7z', size: 55485130, sha256: '878513bbc698114db563c476bfaa005990028fca3ad20d24a2b66da881a854c8' },
  { name: 'Netch-2.3.1-winui-x64-framework-dependent.7z', size: 43113746, sha256: 'f45a2dda549b2d7763de9188265526a5dd0dc0f663f3df5803cd0b538e5f003f' }
]

export async function request(address, headers = {}, method = 'GET') {
  for (let attempt = 0; ; attempt++) {
    try {
      const response = await fetch(address, { headers, method, signal: AbortSignal.timeout(30000), redirect: 'error' })
      if (response.ok) return response
      throw new Error(`HTTP ${response.status}: ${address}`)
    } catch (e) {
      if (attempt >= 2) throw e
      await new Promise(resolve => setTimeout(resolve, 2000 * (attempt + 1)))
    }
  }
}

export async function api(endpoint, token = process.env.GH_TOKEN) {
  const response = await request('https://api.github.com/' + endpoint, token ? { Authorization: 'Bearer ' + token } : {})
  return response.json()
}

export function asset(release, repository, name, pin) {
  const matches = release.assets.filter(a => a.name === name)
  assert.equal(matches.length, 1, `Expected one ${name}`)
  const a = matches[0]
  assert.equal(a.state, 'uploaded')
  assert(Number.isSafeInteger(a.size) && a.size > 0)
  assert.equal(a.browser_download_url, `https://github.com/${repository}/releases/download/${release.tag_name}/${name}`)
  if (a.digest) assert.match(a.digest, /^sha256:[a-f0-9]{64}$/)
  const sha256 = a.digest?.slice(7) ?? pin
  assert.match(sha256, /^[a-f0-9]{64}$/, 'Missing trusted digest')
  if (pin) assert.equal(sha256, pin)
  return { name, size: a.size, sha256 }
}

export function validateBullets(text) {
  assert(text.split('\n').every(line => line.startsWith('- ') && !/[<>{}\[\]\\]|```|~~~/.test(line)),
    'Release notes must be simple Markdown bullets')
}

export function releaseNotes(notes, tag) {
  const normalized = notes.replaceAll('\r\n', '\n').trim()
  const parts = normalized.match(/^## 中文更新日志\n+([\s\S]+?)\n+## English Changelog\n+([\s\S]+)$/)
  assert(parts, 'Missing bilingual release notes')
  const zh = parts[1].trim(), en = parts[2].trim()
  if (!tag.includes('-')) {
    validateBullets(zh)
    validateBullets(en)
  }
  return { normalized, zh, en }
}

export function application(release, tag, commit, notes, expected) {
  assert.match(tag, versionPattern)
  assert.match(commit, /^[a-f0-9]{40}$/)
  assert(!release.draft && release.published_at && release.tag_name === tag && release.prerelease === tag.includes('-'))
  assert.equal(release.assets.length, 2)
  const releaseUrl = `https://github.com/${repo}/releases/tag/${tag}`
  assert.equal(release.html_url, releaseUrl)
  const { normalized, zh, en } = releaseNotes(notes, tag)
  const body = release.body.replaceAll('\r\n', '\n')
  assert(body.startsWith(normalized + '\n') && body.includes('## 下载与启动 / Download & Launch'))
  const table = body.split('\n## SHA256\n')
  assert.equal(table.length, 2)
  const rows = table[1].split('\n').filter(line => line.startsWith('| `'))
  assert.equal(rows.length, 2)
  const files = ['self-contained', 'framework-dependent'].map((kind, i) => {
    const file = asset(release, repo, `Netch-${tag}-winui-x64-${kind}.7z`)
    assert(rows.includes('| `' + file.name + '` | `' + file.sha256 + '` |'))
    if (expected) assert.deepEqual(file, expected[i])
    return file
  })
  return { version: tag, tag, commit, releaseUrl, zh, en,
    selfContained: files[0], frameworkDependent: files[1] }
}

export function mergeApp(old, candidate) {
  const channel = candidate.tag.includes('-') ? 'prerelease' : 'stable'
  const before = old?.[channel]
  if (before) {
    const order = compare(candidate.version, before.version)
    assert(order >= 0, 'Older release cannot replace the current version')
    if (!order) assert.deepEqual(candidate, before, 'Published release changed')
  }
  const result = { ...old, [channel]: candidate }
  assert(result.stable, 'Bootstrap stable first')
  return result
}

export function rules(release, ref = 'HEAD') {
  const pacTag = release.tag_name
  assert.match(pacTag, /^\d{12}$/)
  assert(!release.draft && !release.prerelease && release.published_at)
  const pac = ['proxy-list.txt', 'gfw.txt', 'direct-list.txt'].map(name => asset(release, pacRepo, name))
  const commit = git('log', '-1', '--format=%H', ref, '--', modes).toString().trim()
  assert.match(commit, /^[0-9a-f]{40}$/)
  const entries = git('ls-tree', '-rz', commit, '--', modes).toString().split('\0').filter(Boolean)
  const files = entries.filter(row => row.endsWith('.json')).map(row => {
    const [meta, path] = row.split('\t')
    const [, kind, blob] = meta.split(' ')
    assert(kind === 'blob' && meta.startsWith('100644 ') && path.startsWith(modes + '/'))
    const name = path.slice(modes.length + 1)
    assert(name.toLowerCase() !== '.manifest.json' && name.split('/').every(part =>
      part && !/[. ]$|[\\:*?"<>|]/.test(part) && !/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)/i.test(part)))
    const bytes = git('cat-file', 'blob', blob)
    JSON.parse(bytes.toString().replace(/^\uFEFF/, ''))
    return { name, blob, size: bytes.length, sha256: sha256(bytes) }
  })
  assert(files.length && new Set(files.map(f => f.name.toLowerCase())).size === files.length)
  return { source: repo + '/v2/' + modes, commit, modes: files, pacRepo, pacTag, pac }
}

export const coreSources = {
  'Mihomo': ['MetaCubeX/mihomo', v => `mihomo-windows-amd64-v1-v${v}.zip`],
  'sing-box': ['SagerNet/sing-box', v => `sing-box-${v}-windows-amd64.zip`],
  'Xray-core': ['XTLS/Xray-core', () => 'Xray-windows-64.zip'],
  'tun2socks': ['xjasonlyu/tun2socks', () => 'tun2socks-windows-amd64.zip'],
  'pcap2socks': ['zhxie/pcap2socks', v => `pcap2socks-v${v}-windows-amd64.zip`],
  'WinTUN': ['www.wintun.net', v => `wintun-${v}.zip`]
}

function pinned(name, version) {
  if (name === 'sing-box') {
    const match = readFileSync('Netch.Core/Services/OptionalCore.cs', 'utf8').match(/new\("sing-box", "([^"]+)",\s*"([0-9a-f]+)"/)
    return match[1] === version ? match[2] : undefined
  }
  const section = readFileSync('Other/cores.psd1', 'utf8').split('Url = ').find(s => s.startsWith("'") &&
    s.split("'")[1].endsWith('/' + coreSources[name][1](version)) &&
    (name === 'WinTUN' || s.split("'")[1].includes('/v' + version + '/')))
  return section?.match(/ArchiveSha256 = '([a-f0-9]{64})'/)?.[1]
}

export function core(name, release) {
  const [repo, filename] = coreSources[name]
  const tag = release.tag_name
  assert(!release.draft && !release.prerelease && Number.isFinite(Date.parse(release.published_at)))
  assert.match(tag, /^v\d+\.\d+\.\d+$/)
  const version = tag.slice(1)
  return { repo, tag, version, arch: 'windows-amd64', publishedAt: release.published_at,
    file: asset(release, repo, filename(version), pinned(name, version)) }
}

export function wintun(html, headers) {
  const match = html.match(/href="builds\/wintun-(\d+\.\d+\.\d+)\.zip"[^]*?SHA2-256:\s*<code>([a-f0-9]{64})<\/code>/)
  assert(match, 'Missing WinTUN release or official hash')
  const [, version, sha256] = match
  const pin = pinned('WinTUN', version)
  if (pin) assert.equal(pin, sha256)
  const size = Number(headers.get('content-length'))
  assert(Number.isSafeInteger(size) && size > 0)
  return { repo: 'www.wintun.net', tag: version, version, arch: 'windows-amd64',
    publishedAt: new Date(headers.get('last-modified') ?? '').toISOString(),
    file: { name: coreSources.WinTUN[1](version), size, sha256 } }
}

export async function latest(name) {
  if (name !== 'WinTUN')
    return core(name, await api('repos/' + coreSources[name][0] + '/releases/latest'))
  const html = await (await request('https://www.wintun.net/')).text()
  const link = html.match(/href="(builds\/wintun-\d+\.\d+\.\d+\.zip)"/)
  const { headers } = await request('https://www.wintun.net/' + link[1], {}, 'HEAD')
  return wintun(html, headers)
}
