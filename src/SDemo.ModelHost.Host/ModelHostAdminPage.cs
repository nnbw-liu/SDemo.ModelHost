namespace SDemo.ModelHost.Host;

internal static class ModelHostAdminPage
{
    public const string Html = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>ModelHost 管理台</title>
<style>
:root { color-scheme: light dark; --bg:#f6f7fb; --card:#fff; --fg:#1c2230; --muted:#667085; --line:#e4e7ec; --accent:#4f46e5; }
@media (prefers-color-scheme: dark) { :root { --bg:#111318; --card:#1a1d25; --fg:#e7e9ee; --muted:#98a2b3; --line:#2b303b; --accent:#818cf8; } }
* { box-sizing: border-box; } body { margin:0; font:14px/1.5 system-ui, "Segoe UI", sans-serif; background:var(--bg); color:var(--fg); }
header { padding:16px 24px; border-bottom:1px solid var(--line); display:flex; gap:12px; align-items:center; flex-wrap:wrap; }
h1 { font-size:18px; margin:0 auto 0 0; } input,button { font:inherit; }
input { padding:8px 10px; border:1px solid var(--line); border-radius:8px; background:var(--card); color:var(--fg); min-width:260px; }
button { padding:8px 14px; border:0; border-radius:8px; background:var(--accent); color:#fff; cursor:pointer; }
main { padding:20px 24px; display:grid; gap:16px; grid-template-columns:repeat(auto-fit,minmax(420px,1fr)); }
section { background:var(--card); border:1px solid var(--line); border-radius:12px; padding:14px 16px; overflow:auto; max-height:70vh; }
h2 { font-size:15px; margin:0 0 10px; display:flex; justify-content:space-between; gap:8px; align-items:center; }
table { width:100%; border-collapse:collapse; font-size:12.5px; } th,td { text-align:left; padding:6px 8px; border-bottom:1px solid var(--line); vertical-align:top; word-break:break-word; }
th { color:var(--muted); font-weight:600; } .muted { color:var(--muted); } .err { color:#d92d20; }
pre { margin:0; font-size:12px; white-space:pre-wrap; }
</style>
</head>
<body>
<header>
  <h1>ModelHost 管理台</h1>
  <input id="token" type="password" placeholder="管理员 token（localData\admin.token）" autocomplete="off">
  <button id="connect">连接</button>
  <button id="refresh">刷新</button>
</header>
<main>
  <section><h2>别名 / ACL <span id="s-aliases" class="muted"></span></h2><div id="aliases"></div></section>
  <section><h2>本地模型 / 清单 <span id="s-models" class="muted"></span></h2><div id="models"></div></section>
  <section><h2>用量（30 天）</h2><div id="usage"></div></section>
  <section><h2>异步任务 <span id="s-jobs" class="muted"></span></h2><div id="jobs"></div></section>
  <section><h2>最近审计 <span id="s-audit" class="muted"></span></h2><div id="audit"></div></section>
</main>
<script>
const $ = id => document.getElementById(id);
let token = sessionStorage.getItem('mh_admin_token') || '';
$('token').value = token;
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
function table(cols, rows) {
  if (!rows || !rows.length) return '<p class="muted">暂无数据</p>';
  return '<table><thead><tr>' + cols.map(c => `<th>${esc(c[0])}</th>`).join('') + '</tr></thead><tbody>' +
    rows.map(r => '<tr>' + cols.map(c => `<td>${esc(c[1](r))}</td>`).join('') + '</tr>').join('') + '</tbody></table>';
}
async function api(path) {
  const res = await fetch(path, { headers: { 'X-SDemo-Admin-Token': token } });
  if (!res.ok) throw new Error('HTTP ' + res.status + (await res.text()));
  return res.json();
}
async function load() {
  if (!token) return;
  try {
    const [overview, audit, jobs, models] = await Promise.all([
      api('/v1/admin/overview'), api('/v1/admin/audit?limit=100'),
      api('/v1/admin/jobs'), api('/v1/admin/models')
    ]);
    $('s-aliases').textContent = (overview.aliases || []).length + ' 条';
    $('aliases').innerHTML = table([
      ['别名', r => r.id], ['后端', r => r.backend], ['能力', r => (r.capabilities || []).join(',')],
      ['目标', r => r.backend === 'local' ? `${r.localModelPath || ''} (${r.localMode || 'chat'}, ${r.localDevice || 'auto'})` : `${r.providerId} / ${r.upstreamModel}`],
      ['应用', r => (r.allowedApps || []).join(',')]
    ], overview.aliases);
    $('s-models').textContent = (models.models || []).length + ' 条清单';
    $('models').innerHTML = table([
      ['id', r => r.id], ['文件', r => r.fileName], ['大小', r => r.sizeBytes], ['存在', r => r.exists ? '✓' : '✗'],
      ['sha256', r => (r.sha256 || '').slice(0, 12) + '…'], ['url', r => r.url || '']
    ], models.models);
    $('usage').innerHTML = table([
      ['app', r => r.appId], ['别名', r => r.aliasId || ''], ['调用', r => r.calls],
      ['tokens', r => r.totalTokens], ['音频秒', r => r.audioSeconds], ['费用', r => r.costCny == null ? 'null' : r.costCny]
    ], overview.usage);
    $('s-jobs').textContent = (jobs.jobs || []).length + ' 个';
    $('jobs').innerHTML = table([
      ['id', r => r.id], ['app', r => r.appId], ['类型', r => r.kind], ['别名', r => r.aliasId],
      ['状态', r => r.status], ['进度', r => r.progress], ['过期', r => r.expiresAt || '']
    ], jobs.jobs);
    $('s-audit').textContent = (audit.audit || []).length + ' 条';
    $('audit').innerHTML = table([
      ['时间', r => r.createdAt], ['app', r => r.appId], ['别名', r => r.aliasId || ''], ['状态', r => r.status],
      ['错误', r => r.errorCode || ''], ['tokens', r => r.totalTokens ?? ''], ['音频秒', r => r.audioSeconds ?? '']
    ], audit.audit);
  } catch (e) {
    $('aliases').innerHTML = `<p class="err">${esc(e.message)}</p>`;
  }
}
$('connect').onclick = () => { token = $('token').value.trim(); sessionStorage.setItem('mh_admin_token', token); load(); };
$('refresh').onclick = load;
if (token) load();
</script>
</body>
</html>
""";
}
