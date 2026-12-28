// Optional Windows smoke test. Only an isolated Codex registration and synthetic records.
// No model turn, credentials, real task queries or changes to the user's Codex setup.
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { mkdirSync, mkdtempSync, realpathSync } from 'node:fs'
import path from 'node:path'
import { createInterface } from 'node:readline'
import { randomUUID } from 'node:crypto'
import { setTimeout as delay } from 'node:timers/promises'

const root = path.resolve(import.meta.dirname, '..')
const requestDemo = process.argv.includes('--request-demo')
const folder = process.argv.slice(2).find(arg => arg !== '--request-demo') ?? path.join(root, 'src/Automation/bin/Debug/net10.0-windows')
const cli = realpathSync(path.join(folder, 'wcal.exe'))
const server = 'windowscalendar-demo'
const artifacts = path.join(root, 'artifacts')
mkdirSync(artifacts, { recursive: true })
const home = mkdtempSync(path.join(artifacts, 'codex-smoke-'))
const options = { env: { ...process.env, CODEX_HOME: home }, cwd: home, windowsHide: true }
const registration = (...args) => execFileSync('codex.exe', ['mcp', ...args], { ...options, encoding: 'utf8' })
const listed = () => JSON.parse(registration('list', '--json')).some(row => row.name === server)
const demo = process.env.WCAL_DEMO_SESSION
if (requestDemo) assert(demo, 'Use Test-Automation.ps1 -ExerciseCodex')
if (demo) assert.match(demo, /^[a-f0-9]{32}$/)
const session = demo ? ['--env', 'WCAL_DEMO_SESSION=' + demo] : []
const params = ['mcp', 'serve', '--stdio', '--demo']
assert.equal(listed(), false, 'Expected a fresh profile')
registration('add', server, ...session, '--', cli, ...params)
const configured = JSON.parse(registration('get', server, '--json'))
assert.equal(configured.name, server)
assert.equal(configured.transport.type, 'stdio')
assert.equal(configured.transport.command, cli)
assert.deepEqual(configured.transport.args, params)
assert.equal(listed(), true)
const child = spawn('codex.exe', ['app-server', '--listen', 'stdio://'], { ...options, stdio: ['pipe', 'pipe', 'ignore'] })
const lines = createInterface({ input: child.stdout })
let sequence = 0
const pending = new Map()

lines.on('line', line => {
  const frame = JSON.parse(line)
  if (frame.id != null && !frame.method) pending.get(frame.id)?.(frame)
})

function send(message) {
  child.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n')
}

function request(method, params) {
  const id = ++sequence
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(Error('Timeout in ' + method)), 20000)
    pending.set(id, frame => {
      clearTimeout(timer)
      pending.delete(id)
      if (frame.error) reject(Error(method + ' failed (' + frame.error.code + ')'))
      else resolve(frame.result)
    })
    send({ method, params, id })
  })
}

try {
  await request('initialize', {
    clientInfo: { name: 'windowscalendar_smoke', title: 'WindowsCalendar smoke', version: '1.0.0' },
    capabilities: { experimentalApi: true }
  })
  send({ method: 'initialized' })
  const status = await request('mcpServerStatus/list', { serverName: server })
  const tools = Object.keys(status.data.find(s => s.name === server)?.tools ?? {})
  assert(tools.includes('system_status'), 'Check the desktop demo and its permissions.')
  const { thread } = await request('thread/start', { cwd: home, ephemeral: true })
  async function call(tool, args) {
    const result = await request('mcpServer/tool/call', { threadId: thread.id, server, tool, arguments: args })
    assert.equal(result.structuredContent?.ok, true, tool)
    return result.structuredContent.data
  }
  const info = await call('system_status', {})
  assert.equal(info.mode, 'demo')
  assert.equal(info.access, requestDemo ? 'write' : 'read')
  assert.deepEqual([...tools].sort(), [...info.availableTools].sort(), 'Codex discovery must match desktop permissions.')
  const read = ['system_status', 'source_list', 'agenda_list', 'event_list', 'event_get', 'task_list', 'task_get']
  if (requestDemo) {
    for (const name of [...read, 'task_create', 'change_apply', 'change_status', 'file_upload', 'file_download',
      'demo_note_list', 'demo_note_export', 'demo_note_change']) assert(tools.includes(name), name)
    assert.equal((await call('demo_note_list', { section: 'folders' })).available, true)
  } else assert.deepEqual([...tools].sort(), read.sort())
  const tasks = await call('task_list', { query: '样书', state: 'all' })
  assert(tasks.items.some(item => item.title === '归还图书馆的样书' && item.kind === 'task' && item.id))
  const date = new Date()
  const localDay = d => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10)
  const from = localDay(date)
  date.setDate(date.getDate() + 1)
  const agenda = await call('agenda_list', { from, toExclusive: localDay(date), timeZone: info.timeZone })
  assert(agenda.items.some(item => item.title === '春季展览设计评审' && item.kind === 'event' && item.id))
  if (requestDemo) {
    const title = 'Codex 本机演示核对'
    const preview = await call('task_create', { title })
    assert.equal(preview.approval, 'local')
    const requestId = randomUUID()
    const command = { previewId: preview.previewId, requestId }
    const queued = await call('change_apply', command)
    assert.equal(queued.state, 'awaitingApproval')
    let state = queued
    for (let count = 0; count < 40 && state.state === 'awaitingApproval'; count++) {
      await delay(350)
      state = await call('change_status', { requestId })
    }
    assert.equal(state.state, 'localSaved')
    assert.equal((await call('change_apply', command)).id, state.id)
    assert.equal((await call('task_get', { id: state.id })).title, title)
    assert.equal((await call('task_list', { query: title })).items.length, 1)
    console.log(`Codex discovered ${tools.length} tools, read demo note folders and verified task approval, status and replay.`)
  } else console.log('Codex discovered 7 tools and read demo status, task and agenda.')
} finally {
  child.stdin.end()
  setTimeout(() => child.kill(), 3000).unref()
  registration('remove', server)
  assert.equal(listed(), false, 'Registration was not removed from the test profile')
  console.log('Codex tested registration, literal app path, arguments and removal in an isolated profile.')
}
