// Node.js 24 + marked 17.0.5. Run at the repository root, with marked on NODE_PATH.
// Only trusted repository Markdown is included. Never render user calendar content here.
const fs = require('node:fs')
const path = require('node:path')
const { marked } = require('marked')
const root = path.resolve(__dirname, '..')
const read = p => fs.readFileSync(path.join(root,p), 'utf8').replace(/\r\n/g,'\n')
const chapters = [
  ['handoff','开发交接','docs/HANDOFF.md'],
  ['plan','桌面与托盘','docs/development-plan.md'],
  ['sync','两路同步','docs/sync-contracts.md'],
  ['automation','Codex 与 Dot','docs/automation.md'],
  ['guide','给助手的指令','docs/agent-usage.md'],
  ['release','本地打包与更新','docs/release.md'],
  ['tests','验收记录','docs/acceptance.md'],
  ['reuse','上游代码与许可','docs/github-reuse-assessment.md'],
  ['terms','术语','GLOSSARY.md'],
  ['rules','仓库约定','AGENTS.md']
]
const htmlFile = 'docs/development-plan.html'
const base = read(htmlFile)
const first = base.indexOf('<main id="read">')
const last = base.indexOf('</main>')
if (first<0 || last<=first) throw Error('Missing document container')
const ids = new Map(chapters.map(([id,,file]) => [file,id]))
ids.set('README.md','start')
ids.set(htmlFile,'read')
function render([id,,file]) {
  const notes = new Map()
  const md = read(file).trim().replace(/^# (.+)\n/, '## $1\n')
    .replace(/^\[\^(\d+)\]: (.+)$/gm, (_,key,body) => { notes.set(key,body); return '' })
    .replace(/\[\^(\d+)\]/g, (_,key) => {
      if(!notes.has(key))throw Error('Missing note '+file+' '+key)
      return '<sup><a href="#'+id+'-ref-'+key+'">['+key+']</a></sup>'
    })
  let n=0
  let body=marked.parse(md).replace(/<(\/?)h([23])>/g,(_,end,level)=>{
    if(!end)n++
    return '<'+end+'h'+(n===1?2:Number(level)+1)+'>'
  })
  if (notes.size) body += '<ol class="refs">'+[...notes].map(([key,text])=>'<li id="'+id+'-ref-'+key+'">'+marked.parseInline(text)+'</li>').join('\n')+'</ol>'
  body = body.replace(/href="([^"]+)"/g,(_,href) => {
    if (href.startsWith('#') || href.startsWith('https://')) return 'href="'+href+'"'
    const resolved = path.posix.normalize(path.posix.join(path.posix.dirname(file),href))
    if(ids.has(resolved))return 'href="#'+ids.get(resolved)+'"'
    if(!resolved.startsWith('contracts/') || !fs.existsSync(path.join(root,resolved)))throw Error('Check '+href)
    return 'href="../'+resolved+'"'
  }).replaceAll('<table>','<div class="table-box" tabindex="0"><table>').replaceAll('</table>','</table></div>')
  body = body.replace(/<pre><code class="language-mermaid">[\s\S]*?<\/code><\/pre>/g,
    '<figure class="map"><figcaption>桌面与自动化共用一个写入进程</figcaption><div><b>桌面与托盘</b><b>Codex / Dot → CLI 或 MCP</b></div><p>↓　同一套授权、预览与写入校验　↓</p><strong>应用核心　↔　本地 SQLite 与待提交队列</strong><p>↓　各自读写原账户　↓</p><div><b>iCloud 日历<br>↕<br>iPhone 日历</b><b>经典 Outlook 任务<br>↕ 个人账户 ↕<br>iPhone 提醒事项</b></div></figure>')
  return '<section id="'+id+'">\n'+body+'</section>'
}
const toc = '<nav aria-label="开发文档目录"><h2>开发文档</h2>'+chapters.map(([id,short])=>'<a href="#'+id+'">'+short+'</a>').join('')+'<a href="#start">返回页首 ↑</a></nav>'
const summary = '<div class="summary"><p><strong>下一步从 P0.1 开始。</strong> 经典 Outlook 与手机的基本往返已经独立验证。桌面面板、两路同步与自动化服务仍待实现。</p><p>本页由同一仓库的 Markdown 生成。上方可勾选或改期，演示数据不会写入任何账户。</p></div>'
const main = ['<main id="read">',toc,'<article>',summary,...chapters.map(render),'</article>'].join('\n')
fs.writeFileSync(path.join(root,htmlFile),base.slice(0,first)+main+'\n'+base.slice(last))
console.log('Rendered '+chapters.length+' chapters from Markdown.')
