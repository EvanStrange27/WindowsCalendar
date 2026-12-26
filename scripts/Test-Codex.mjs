// Optional Windows smoke test. Only an isolated Codex registration and synthetic records.
// No model turn, credentials, real task queries or changes to the user's Codex setup.
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { mkdirSync, mkdtempSync, realpathSync } from 'node:fs'
import path from 'node:path'
import { createInterface } from 'node:readline'

const root = path.resolve(import.meta.dirname, '..')
const folder = process.argv[2] ?? path.join(root, 'src/Automation/bin/Debug/net10.0-windows')
const cli = realpathSync(path.join(folder, 'wcal.exe'))
const server = 'windowscalendar-preview'
const artifacts = path.join(root, 'artifacts')
mkdirSync(artifacts, { recursive: true })
const home = mkdtempSync(path.join(artifacts, 'codex-smoke-'))
const options = { env: { ...process.env, CODEX_HOME: home }, cwd: home, windowsHide: true }
const demo = process.env.WCAL_DEMO_SESSION
if (demo) assert.match(demo, /^[a-f0-9]{32}$/)
const session = demo ? ['--env', 'WCAL_DEMO_SESSION=' + demo] : []
execFileSync('codex.exe', ['mcp', 'add', server, ...session, '--', cli, 'mcp', 'serve', '--stdio', '--demo'], options)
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
  assert.equal(tools.length, 7, 'Start WindowsCalendar --demo and turn off privacy mode.')
  const { thread } = await request('thread/start', { cwd: home, ephemeral: true })
  async function call(tool, args) {
    const result = await request('mcpServer/tool/call', { threadId: thread.id, server, tool, arguments: args })
    assert.equal(result.structuredContent?.ok, true, tool)
    return result.structuredContent.data
  }
  const info = await call('system_status', {})
  assert.equal(info.access, 'read')
  const tasks = await call('task_list', { query: '样书', state: 'all' })
  assert(tasks.items.some(item => item.title === '归还图书馆的样书' && item.kind === 'task' && item.id))
  const date = new Date()
  const localDay = d => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10)
  const from = localDay(date)
  date.setDate(date.getDate() + 1)
  const agenda = await call('agenda_list', { from, toExclusive: localDay(date), timeZone: info.timeZone })
  assert(agenda.items.some(item => item.title === '春季展览设计评审' && item.kind === 'event' && item.id))
  console.log('Codex discovered 7 tools and read demo status, task and agenda.')
} finally {
  child.stdin.end()
  setTimeout(() => child.kill(), 3000).unref()
}
