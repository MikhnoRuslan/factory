// Files the factory stores for a project (T-036): the same rules as the backend's ProjectFiles and
// ProjectFilesImport, so the mock API behaves like the real one. The UI uses the path and text helpers.
import type { FileChange, FileIssue } from '../api/types'

export interface StoredFile {
  path: string
  content: Uint8Array
  executable: boolean
}

export const FACTORY_FOLDER = '.factory/'
export const AGENTS_MD = 'AGENTS.md'
export const CLAUDE_MD = 'CLAUDE.md'
export const SKILL_FILE = 'SKILL.md'
export const MAX_SKILL_FILES = 200
export const MAX_SKILL_BYTES = 1024 * 1024
export const MAX_FILES = 2000
export const MAX_BYTES = 20 * 1024 * 1024

const encoder = new TextEncoder()
const strict = new TextDecoder('utf-8', { fatal: true })
const lenient = new TextDecoder()

/** A size for people: bytes, KB or MB. */
export function formatBytes(n: number): string {
  if (n < 1024) return `${n} B`
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`
  return `${(n / 1024 / 1024).toFixed(1)} MB`
}

export const fromText =(path: string, text: string, executable = false): StoredFile => ({ path, content: encoder.encode(text), executable })
export const textOf = (file: StoredFile) => lenient.decode(file.content)

/** Forward slashes, relative to the repository root, no `.` or `..` parts; undefined when it cannot be one. */
export function normalizePath(raw: string): string | undefined {
  let path = raw.replaceAll('\\', '/')
  while (path.startsWith('./')) path = path.slice(2)
  if (path === '' || path.startsWith('/') || path.includes(':') || path.endsWith('/')) return undefined
  const control = (p: string) => [...p].some((c) => c.charCodeAt(0) < 0x20)
  return path.split('/').some((p) => p === '' || p === '.' || p === '..' || control(p)) ? undefined : path
}

/** `.factory/` except `factory.yaml` (the profile has its own versions), and the agent rules files at the root. */
export const isStoredPath = (path: string) =>
  path === AGENTS_MD || path === CLAUDE_MD || (path.startsWith(FACTORY_FOLDER) && path !== `${FACTORY_FOLDER}factory.yaml` && path.length > FACTORY_FOLDER.length)

export function isBinary(content: Uint8Array): boolean {
  if (content.subarray(0, 8000).includes(0)) return true
  try {
    strict.decode(content)
    return false
  } catch {
    return true
  }
}

export const isScript = (path: string, content: Uint8Array) =>
  /\.(sh|bash)$/i.test(path) || (content.length > 2 && content[0] === 0x23 && content[1] === 0x21)

/** Scripts get the executable flag and LF line ends, whatever machine they came from. */
export function normalizeFile(file: StoredFile): StoredFile {
  if (!isScript(file.path, file.content) || isBinary(file.content)) return file
  const text = textOf(file)
  return { path: file.path, content: text.includes('\r') ? encoder.encode(text.replace(/\r\n?/g, '\n')) : file.content, executable: true }
}

export const skillName = (folder: string) => folder.replace(/\/+$/, '').split('/').at(-1) ?? folder
export const profilePath = (folder: string) => (folder.startsWith(FACTORY_FOLDER) ? folder.slice(FACTORY_FOLDER.length) : folder)

/** Skill folders: folders under `.factory/` with a `SKILL.md`. */
export const skillFolders = (files: StoredFile[]) =>
  files.map((f) => f.path).filter((p) => p.startsWith(FACTORY_FOLDER) && p.endsWith(`/${SKILL_FILE}`)).map((p) => p.slice(0, -(SKILL_FILE.length + 1))).sort()

/** The files under a folder, by path relative to it. */
export function folderFiles(files: StoredFile[], folder: string): Map<string, StoredFile> {
  const prefix = `${folder.replace(/\/+$/, '')}/`
  return new Map(files.filter((f) => f.path.startsWith(prefix)).map((f) => [f.path.slice(prefix.length), f]))
}

/** Top-level keys of a `SKILL.md` front matter, or undefined when it has none. */
export function frontMatter(text: string): Record<string, string> | undefined {
  const lines = text.replace(/\r\n?/g, '\n').split('\n')
  if (lines.length < 2 || lines[0]?.trim() !== '---') return undefined
  const end = lines.findIndex((l, i) => i > 0 && l.trim() === '---')
  if (end < 0) return undefined
  const keys: Record<string, string> = {}
  for (const line of lines.slice(1, end)) {
    const match = /^([A-Za-z][\w-]*):(.*)$/.exec(line)
    if (match) keys[match[1]!] = match[2]!.trim().replace(/^["']|["']$/g, '')
  }
  return keys
}

const SECRETS: [string, RegExp][] = [
  ['private_key', /-----BEGIN [A-Z ]*PRIVATE KEY-----/],
  ['github_token', /\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})/],
  ['aws_access_key', /\b(AKIA|ASIA)[0-9A-Z]{16}\b/],
  ['slack_token', /\bxox[abprs]-[A-Za-z0-9-]{10,}/],
  ['api_key', /\bsk-(ant-|proj-)?[A-Za-z0-9_-]{20,}/],
]

/** Every check of a version: skills, secrets in text files, limits. */
export function checkFiles(files: StoredFile[]): FileIssue[] {
  const issues: FileIssue[] = []
  for (const folder of skillFolders(files)) issues.push(...checkSkill(files, folder))
  for (const file of files.filter((f) => !isBinary(f.content))) {
    textOf(file).split('\n').forEach((line, i) => {
      const kind = SECRETS.find(([, pattern]) => pattern.test(line))?.[0]
      if (kind) issues.push({ path: file.path, code: 'secret_found', blocking: true, params: { kind }, line: i + 1 })
    })
  }
  const bytes = files.reduce((sum, f) => sum + f.content.length, 0)
  if (files.length > MAX_FILES || bytes > MAX_BYTES) issues.push({ path: '', code: 'files_too_large', blocking: true, params: { files: MAX_FILES, bytes: MAX_BYTES } })
  issues.push(...collisions(files))
  return issues
}

/**
 * Paths that cannot be laid out together on disk: a file where another file needs a folder (`a` and `a/b`), or paths
 * that differ only in case (one file on Windows and macOS). Mirrors `ProjectFiles.Collisions`.
 */
export function collisions(files: StoredFile[]): FileIssue[] {
  const paths = files.map((f) => f.path).sort((a, b) => (a < b ? -1 : a > b ? 1 : 0))
  const folders = new Map<string, string>()
  for (const path of paths) {
    const parts = path.split('/')
    for (let i = 1; i < parts.length; i++) {
      const key = parts.slice(0, i).join('/').toLowerCase()
      if (!folders.has(key)) folders.set(key, path)
    }
  }
  const issues: FileIssue[] = []
  const seen = new Map<string, string>()
  for (const path of paths) {
    const key = path.toLowerCase()
    const inside = folders.get(key)
    const first = seen.get(key)
    if (inside !== undefined) issues.push({ path, code: 'path_collision', blocking: true, params: { other: inside } })
    else if (first !== undefined) issues.push({ path, code: 'path_collision', blocking: true, params: { other: first } })
    else seen.set(key, path)
  }
  const folderCase = new Map<string, string>()
  for (const path of paths) {
    const parts = path.split('/')
    for (let i = 1; i < parts.length; i++) {
      const folder = parts.slice(0, i).join('/')
      const first = folderCase.get(folder.toLowerCase())
      if (first !== undefined && first !== folder) {
        issues.push({ path, code: 'path_collision', blocking: true, params: { other: first } })
        break
      }
      if (first === undefined) folderCase.set(folder.toLowerCase(), folder)
    }
  }
  return issues
}

/** A hash of the files an import would store (paths, executable flags, bytes), for the apply that follows its preview. */
export async function filesDigest(files: StoredFile[]): Promise<string> {
  const parts: Uint8Array[] = []
  for (const file of [...files].sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))) {
    parts.push(encoder.encode(`${file.path}\0${file.executable ? 1 : 0}\0${file.content.length}\0`), file.content)
  }
  const all = new Uint8Array(parts.reduce((sum, p) => sum + p.length, 0))
  let at = 0
  for (const part of parts) {
    all.set(part, at)
    at += part.length
  }
  const hash = new Uint8Array(await crypto.subtle.digest('SHA-256', all))
  return [...hash].map((b) => b.toString(16).padStart(2, '0')).join('')
}

export function checkSkill(files: StoredFile[], folder: string): FileIssue[] {
  const issues: FileIssue[] = []
  const content = folderFiles(files, folder)
  const main = `${folder}/${SKILL_FILE}`
  const skill = content.get(SKILL_FILE)
  const front = skill && !isBinary(skill.content) ? frontMatter(textOf(skill)) : undefined
  if (!front) {
    issues.push({ path: main, code: 'skill_front_matter', blocking: true })
  } else {
    if (!front.name) issues.push({ path: main, code: 'skill_name_missing', blocking: false })
    if (!front.description) issues.push({ path: main, code: 'skill_description_missing', blocking: true })
    if ('allowed-tools' in front) issues.push({ path: main, code: 'skill_allowed_tools', blocking: false })
  }
  if (content.size > MAX_SKILL_FILES) issues.push({ path: folder, code: 'skill_too_many_files', blocking: true, params: { max: MAX_SKILL_FILES } })
  if ([...content.values()].reduce((sum, f) => sum + f.content.length, 0) > MAX_SKILL_BYTES) {
    issues.push({ path: folder, code: 'skill_too_large', blocking: true, params: { max: MAX_SKILL_BYTES } })
  }
  for (const [relative, file] of content) {
    if (isBinary(file.content)) continue
    textOf(file).replace(/\r\n?/g, '\n').split('\n').forEach((line, i) => {
      if (line.includes('.claude/skills/')) issues.push({ path: file.path, code: 'skill_hard_path', blocking: false, line: i + 1 })
      if (relative === SKILL_FILE && line.includes('$ARGUMENTS')) issues.push({ path: file.path, code: 'skill_arguments', blocking: false, line: i + 1 })
      if (!/\.md$/i.test(relative)) return
      for (const match of line.matchAll(/\]\(([^)\s]+)(\s+"[^"]*")?\)/g)) {
        const code = linkIssue(content, relative, match[1]!)
        if (code) issues.push({ path: file.path, code, blocking: code === 'skill_link_outside', params: { link: match[1]! }, line: i + 1 })
      }
    })
  }
  return issues
}

function linkIssue(content: Map<string, StoredFile>, from: string, target: string): 'skill_link_outside' | 'skill_link_missing' | undefined {
  if (!target || target.startsWith('#') || target.startsWith('/') || target.includes('://') || /^mailto:/i.test(target) || target.includes('$')) return undefined
  const path = target.split(/[#?]/)[0]
  if (!path) return undefined
  const parts = from.split('/').slice(0, -1)
  for (const part of decodeURIComponent(path).split('/')) {
    if (part === '' || part === '.') continue
    if (part === '..') {
      if (parts.length === 0) return 'skill_link_outside'
      parts.pop()
    } else {
      parts.push(part)
    }
  }
  const resolved = parts.join('/')
  return content.has(resolved) || [...content.keys()].some((k) => k.startsWith(`${resolved}/`)) ? undefined : 'skill_link_missing'
}

/** Entries the factory keeps from an archive or a folder, under their stored paths and normalized. */
export function selectImport(entries: StoredFile[]): { files: StoredFile[]; issues: FileIssue[] } {
  const issues: FileIssue[] = []
  let normalized: StoredFile[] = []
  for (const entry of entries) {
    const path = normalizePath(entry.path)
    if (path) normalized.push({ ...entry, path })
    else issues.push({ path: entry.path, code: 'path_invalid', blocking: true })
  }

  const atRoot = (p: string) => p.startsWith(FACTORY_FOLDER) || p.startsWith('.claude/') || p === AGENTS_MD || p === CLAUDE_MD
  if (normalized.length > 0 && !normalized.some((e) => atRoot(e.path)) && normalized.every((e) => e.path.includes('/'))) {
    const tops = new Set(normalized.map((e) => e.path.split('/')[0]))
    if (tops.size === 1) {
      const top = [...tops][0]!
      normalized = normalized.map((e) => ({ ...e, path: e.path.slice(top.length + 1) }))
    }
  }

  const files = new Map<string, StoredFile>()
  for (const entry of normalized) {
    if (entry.path === `${FACTORY_FOLDER}factory.yaml`) {
      issues.push({ path: entry.path, code: 'profile_skipped', blocking: false })
      continue
    }
    let stored: string | undefined
    if (entry.path.startsWith('.claude/skills/') && entry.path.split('/').length >= 4) {
      const folder = `${FACTORY_FOLDER}skills/${entry.path.split('/')[2]}`
      if (normalized.some((e) => e.path.startsWith(`${folder}/`))) {
        if (!issues.some((i) => i.code === 'skill_conflict' && i.path === folder)) issues.push({ path: folder, code: 'skill_conflict', blocking: false })
        continue
      }
      stored = `${FACTORY_FOLDER}skills/${entry.path.slice('.claude/skills/'.length)}`
    } else if (entry.path === '.claude/CLAUDE.md') {
      if (normalized.some((e) => e.path === CLAUDE_MD)) {
        issues.push({ path: entry.path, code: 'rules_duplicate', blocking: false })
        continue
      }
      stored = CLAUDE_MD
    } else if (isStoredPath(entry.path)) {
      stored = entry.path
    }
    if (stored) files.set(stored, normalizeFile({ ...entry, path: stored }))
  }
  return { files: [...files.values()].sort((a, b) => (a.path < b.path ? -1 : 1)), issues }
}

/** Files that differ between two versions, in path order; text files carry a unified diff. */
export function diffFiles(before: StoredFile[], after: StoredFile[]): FileChange[] {
  const a = new Map(before.map((f) => [f.path, f]))
  const b = new Map(after.map((f) => [f.path, f]))
  const paths = [...new Set([...a.keys(), ...b.keys()])].sort()
  const changes: FileChange[] = []
  for (const path of paths) {
    const x = a.get(path)
    const y = b.get(path)
    if (x && y && x.executable === y.executable && sameBytes(x.content, y.content)) continue
    const change = !x ? 'added' : !y ? 'removed' : 'modified'
    const binary = (x && isBinary(x.content)) || (y && isBinary(y.content))
    changes.push(binary ? { path, change } : { path, change, diff: unified(lines(x), lines(y)) })
  }
  return changes
}

const sameBytes = (x: Uint8Array, y: Uint8Array) => x.length === y.length && x.every((v, i) => v === y[i])

function lines(file: StoredFile | undefined): string[] {
  if (!file) return []
  const text = textOf(file).replace(/\r\n?/g, '\n')
  return text === '' ? [] : text.replace(/\n+$/, '').split('\n')
}

/** A unified diff by longest common subsequence, three lines of context. */
export function unified(before: string[], after: string[]): string {
  const n = before.length
  const m = after.length
  const lcs = new Int32Array((n + 1) * (m + 1))
  const at = (i: number, j: number) => lcs[i * (m + 1) + j] ?? 0
  for (let i = n - 1; i >= 0; i--) for (let j = m - 1; j >= 0; j--) lcs[i * (m + 1) + j] = before[i] === after[j] ? at(i + 1, j + 1) + 1 : Math.max(at(i + 1, j), at(i, j + 1))
  const edits: { op: ' ' | '-' | '+'; line: string; old: number; new: number }[] = []
  let p = 0
  let q = 0
  while (p < n || q < m) {
    if (p < n && q < m && before[p] === after[q]) edits.push({ op: ' ', line: before[p]!, old: p++, new: q++ })
    else if (p < n && (q === m || at(p + 1, q) >= at(p, q + 1))) edits.push({ op: '-', line: before[p]!, old: p++, new: q })
    else edits.push({ op: '+', line: after[q]!, old: p, new: q++ })
  }
  let text = '--- before\n+++ after\n'
  let index = 0
  while (index < edits.length) {
    const change = edits.findIndex((e, i) => i >= index && e.op !== ' ')
    if (change < 0) break
    const start = Math.max(index, change - 3)
    let end = change
    for (;;) {
      while (end < edits.length && edits[end]!.op !== ' ') end++
      const next = edits.findIndex((e, i) => i >= end && e.op !== ' ')
      if (next < 0 || next - end > 6) break
      end = next
    }
    end = Math.min(edits.length, end + 3)
    const hunk = edits.slice(start, end)
    text += `@@ -${hunk[0]!.old + 1},${hunk.filter((e) => e.op !== '+').length} +${hunk[0]!.new + 1},${hunk.filter((e) => e.op !== '-').length} @@\n`
    for (const edit of hunk) text += `${edit.op}${edit.line}\n`
    index = end
  }
  return text
}

// ---------- Base64 and zip ----------

export function toBase64(bytes: Uint8Array): string {
  let binary = ''
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000))
  return btoa(binary)
}

export function fromBase64(text: string): Uint8Array {
  const binary = atob(text)
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i)
  return bytes
}

const CRC_TABLE = Array.from({ length: 256 }, (_, n) => {
  let c = n
  for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1
  return c >>> 0
})

function crc32(bytes: Uint8Array): number {
  let crc = 0xffffffff
  for (const b of bytes) crc = CRC_TABLE[(crc ^ b) & 0xff]! ^ (crc >>> 8)
  return (crc ^ 0xffffffff) >>> 0
}

/** A zip archive without compression, with each file's Unix mode (executable or not). */
export function writeZip(files: StoredFile[]): Uint8Array {
  const parts: Uint8Array[] = []
  const central: Uint8Array[] = []
  let offset = 0
  for (const file of files) {
    const name = encoder.encode(file.path)
    const crc = crc32(file.content)
    const local = new DataView(new ArrayBuffer(30))
    local.setUint32(0, 0x04034b50, true)
    local.setUint16(4, 20, true)
    local.setUint16(6, 0x0800, true) // UTF-8 names
    local.setUint32(14, crc, true)
    local.setUint32(18, file.content.length, true)
    local.setUint32(22, file.content.length, true)
    local.setUint16(26, name.length, true)
    parts.push(new Uint8Array(local.buffer), name, file.content)

    const entry = new DataView(new ArrayBuffer(46))
    entry.setUint32(0, 0x02014b50, true)
    entry.setUint16(4, 0x031e, true) // made on Unix, so the mode below counts
    entry.setUint16(6, 20, true)
    entry.setUint16(8, 0x0800, true)
    entry.setUint32(16, crc, true)
    entry.setUint32(20, file.content.length, true)
    entry.setUint32(24, file.content.length, true)
    entry.setUint16(28, name.length, true)
    entry.setUint32(38, ((file.executable ? 0o100755 : 0o100644) << 16) >>> 0, true)
    entry.setUint32(42, offset, true)
    central.push(new Uint8Array(entry.buffer), name)
    offset += 30 + name.length + file.content.length
  }
  const size = central.reduce((s, c) => s + c.length, 0)
  const end = new DataView(new ArrayBuffer(22))
  end.setUint32(0, 0x06054b50, true)
  end.setUint16(8, files.length, true)
  end.setUint16(10, files.length, true)
  end.setUint32(12, size, true)
  end.setUint32(16, offset, true)
  return concat([...parts, ...central, new Uint8Array(end.buffer)])
}

function concat(chunks: Uint8Array[]): Uint8Array {
  const out = new Uint8Array(chunks.reduce((s, c) => s + c.length, 0))
  let at = 0
  for (const c of chunks) {
    out.set(c, at)
    at += c.length
  }
  return out
}

/** Entries and bytes an archive may hold, counted while reading (twice what a version stores), as on the server. */
export const MAX_ZIP_ENTRIES = 2 * MAX_FILES
export const MAX_ZIP_BYTES = 2 * MAX_BYTES

/** The files of a zip archive (stored or deflated). Throws when it is not one, or when it holds too much. */
export async function readZip(zip: Uint8Array): Promise<StoredFile[]> {
  const view = new DataView(zip.buffer, zip.byteOffset, zip.byteLength)
  let eocd = -1
  for (let i = zip.length - 22; i >= Math.max(0, zip.length - 22 - 0xffff); i--) {
    if (view.getUint32(i, true) === 0x06054b50) {
      eocd = i
      break
    }
  }
  if (eocd < 0) throw new Error('not a zip archive')
  const count = view.getUint16(eocd + 10, true)
  if (count > MAX_ZIP_ENTRIES) throw new Error('the archive holds more files than the factory stores')
  let at = view.getUint32(eocd + 16, true)
  const files: StoredFile[] = []
  let total = 0
  for (let n = 0; n < count; n++) {
    if (view.getUint32(at, true) !== 0x02014b50) throw new Error('broken zip archive')
    const method = view.getUint16(at + 10, true)
    const compressed = view.getUint32(at + 20, true)
    const nameLength = view.getUint16(at + 28, true)
    const extraLength = view.getUint16(at + 30, true)
    const commentLength = view.getUint16(at + 32, true)
    const mode = view.getUint32(at + 38, true) >>> 16
    const local = view.getUint32(at + 42, true)
    const path = lenient.decode(zip.subarray(at + 46, at + 46 + nameLength))
    at += 46 + nameLength + extraLength + commentLength
    if (path.endsWith('/') || path.endsWith('\\')) continue
    const start = local + 30 + view.getUint16(local + 26, true) + view.getUint16(local + 28, true)
    const data = zip.subarray(start, start + compressed)
    const content = method === 0 ? data.slice() : method === 8 ? await inflate(data, MAX_ZIP_BYTES - total) : undefined
    if (!content) throw new Error(`unsupported zip compression ${method}`)
    total += content.length
    if (total > MAX_ZIP_BYTES) throw new Error('the archive is larger than the factory stores')
    files.push({ path, content, executable: (mode & 0o111) !== 0 })
  }
  return files
}

/** Inflates raw deflate data, stopping as soon as it gives more than `limit` bytes (a zip bomb stops early). */
async function inflate(data: Uint8Array, limit: number): Promise<Uint8Array> {
  const reader = new Blob([data as BlobPart]).stream().pipeThrough(new DecompressionStream('deflate-raw')).getReader()
  const chunks: Uint8Array[] = []
  let size = 0
  for (;;) {
    const { done, value } = await reader.read()
    if (done) break
    size += value.length
    if (size > limit) {
      await reader.cancel()
      throw new Error('the archive is larger than the factory stores')
    }
    chunks.push(value)
  }
  const out = new Uint8Array(size)
  let at = 0
  for (const chunk of chunks) {
    out.set(chunk, at)
    at += chunk.length
  }
  return out
}

