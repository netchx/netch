import assert from 'node:assert/strict'
import { createPrivateKey, createPublicKey, sign, verify } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { isDeepStrictEqual } from 'node:util'

export const day = 86400000
export const versionPattern = /^(\d+)\.(\d+)\.(\d+)(?:-([a-z]+)\.?(\d+))?$/i
export const keys = JSON.parse(readFileSync(new URL('../../Netch.Core/Resources/update-keys.json', import.meta.url)))
const scope = type => type === 'update' ? 'update' : 'components'
const validity = type => type === 'update' ? 90 : 14

function publicKey(base64) {
  const key = createPublicKey({ key: Buffer.from(base64, 'base64'), type: 'spki', format: 'der' })
  assert.equal(key.asymmetricKeyDetails.namedCurve, 'prime256v1')
  assert.equal(key.export({ type: 'spki', format: 'der' }).toString('base64'), base64)
  return key
}

export function preflight(roots = keys) {
  const seen = new Set()
  for (const group of ['update', 'components']) {
    const entries = Object.entries(roots[group])
    assert(entries.length, `No trusted ${group} keys configured`)
    for (const [id, value] of entries) {
      assert.match(id, /^[a-zA-Z0-9_-]+$/)
      publicKey(value)
      assert(!seen.has(value), 'Independent keys required')
      seen.add(value)
    }
  }
}

export function compare(a, b) {
  const x = versionPattern.exec(a), y = versionPattern.exec(b)
  assert(x && y, 'Invalid release version')
  for (let i = 1; i <= 3; i++) if (+x[i] !== +y[i]) return +x[i] - +y[i]
  if (!x[4] || !y[4]) return Number(!x[4]) - Number(!y[4])
  return x[4].toLowerCase().localeCompare(y[4].toLowerCase(), 'en') || +x[5] - +y[5]
}

export function open(type, envelope, roots = keys, now = Date.now(), allowExpired = false) {
  const { keyId, payload, signature } = envelope
  assert(Object.hasOwn(roots[scope(type)], keyId), 'Unknown key')
  const data = Buffer.from(payload, 'base64'), sig = Buffer.from(signature, 'base64')
  assert.equal(data.toString('base64'), payload)
  assert.equal(sig.toString('base64'), signature)
  assert(verify('sha256', data, { key: publicKey(roots[scope(type)][keyId]), dsaEncoding: 'ieee-p1363' }, sig))
  const doc = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(data))
  const start = Date.parse(doc.generatedAt), end = Date.parse(doc.expiresAt)
  assert(doc.type === type && doc.schemaVersion === 1 && Number.isSafeInteger(doc.revision) && doc.revision > 0)
  assert(start <= now + 300000 && end > start && end - start <= validity(type) * day)
  assert(allowExpired || end > now, 'Expired manifest')
  return doc
}

export function content({ type, generatedAt, expiresAt, revision, schemaVersion, ...body }) {
  return body
}

export function seal(type, body, previous, pem, roots = keys, now = Date.now()) {
  preflight(roots)
  const old = previous && open(type, previous, roots, now, true)
  const key = createPrivateKey(pem)
  const spki = createPublicKey(key).export({ type: 'spki', format: 'der' }).toString('base64')
  const keyId = Object.keys(roots[scope(type)]).find(id => roots[scope(type)][id] === spki)
  assert(keyId, 'Signing key does not match trusted configuration')
  if (old && previous.keyId === keyId && isDeepStrictEqual(content(old), body) &&
      Date.parse(old.expiresAt) - now > (type === 'update' ? 21 : 4) * day)
    return previous
  const data = Buffer.from(JSON.stringify({
    type, schemaVersion: 1, revision: (old?.revision ?? 0) + 1,
    generatedAt: new Date(now).toISOString(), expiresAt: new Date(now + validity(type) * day).toISOString(), ...body
  }))
  const signature = sign('sha256', data, { key, dsaEncoding: 'ieee-p1363' })
  const envelope = { keyId, payload: data.toString('base64'), signature: signature.toString('base64') }
  open(type, envelope, roots, now)
  return envelope
}
