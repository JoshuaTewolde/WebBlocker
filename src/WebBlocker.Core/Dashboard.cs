using System.Text.Json;

namespace WebBlocker.Core;

/// <summary>
/// Builds dashboard.html: one self-contained page (no internet needed) with the last 30
/// days of browsing, today's limits and the unlock history. The data is embedded as JSON
/// and the page draws its charts itself.
/// </summary>
public static class Dashboard
{
    public const int Days = 30;

    public static string DefaultPath => Path.Combine(AppPaths.UserDir, "dashboard.html");

    public sealed record LimitRow(string Domain, int LimitMinutes, double UsedSeconds, bool Reached, bool Unlocked);
    public sealed record EventRow(string Time, int Day, string Kind, string? Domain, string Detail);
    public sealed record RecentRow(string Time, string Browser, string Host, string Title, string Url, double Seconds);

    public sealed record Data(
        string Generated,
        List<string> Days,
        List<string> Hosts,
        List<int[]> HostRows,      // [day, host index, seconds]
        List<string> Browsers,
        List<int[]> BrowserRows,   // [day, browser index, seconds]
        List<int[]> HourRows,      // [day, hour, seconds]
        List<LimitRow> Limits,
        List<EventRow> Events,
        List<RecentRow> Recent);

    public static Data Collect(HistoryStore history, RuleSet rules, IEnumerable<string> limitReached,
        IEnumerable<string> unlocked, IReadOnlyList<BlockEvent> events, DateTime nowUtc, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var firstDayUtc = LocalDay.StartUtc(nowUtc, zone, -(Days - 1));
        var firstDay = LocalDay.Of(firstDayUtc, zone);
        int DayIndex(DateTime utc) => LocalDay.Of(utc, zone).DayNumber - firstDay.DayNumber;

        var visits = history.VisitsSince(firstDayUtc);
        var hosts = new List<string>();
        var hostIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var browsers = new List<string>();
        var byHost = new Dictionary<(int, int), double>();
        var byBrowser = new Dictionary<(int, int), double>();
        var byHour = new Dictionary<(int, int), double>();

        foreach (var v in visits)
        {
            var day = DayIndex(v.StartUtc);
            if (day is < 0 or >= Days) continue;
            var host = v.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? v.Host[4..] : v.Host;
            if (!hostIndex.TryGetValue(host, out var hi)) { hi = hosts.Count; hosts.Add(host); hostIndex[host] = hi; }
            var bi = browsers.IndexOf(v.Browser);
            if (bi < 0) { bi = browsers.Count; browsers.Add(v.Browser); }
            var hour = TimeZoneInfo.ConvertTimeFromUtc(v.StartUtc, zone).Hour;
            var sec = v.Duration.TotalSeconds;
            byHost[(day, hi)] = byHost.GetValueOrDefault((day, hi)) + sec;
            byBrowser[(day, bi)] = byBrowser.GetValueOrDefault((day, bi)) + sec;
            byHour[(day, hour)] = byHour.GetValueOrDefault((day, hour)) + sec;
        }

        var todayUtc = LocalDay.StartUtc(nowUtc, zone);
        var todayByHost = history.TimeByHostSince(todayUtc);
        var reached = new HashSet<string>(limitReached, StringComparer.OrdinalIgnoreCase);
        var open = new HashSet<string>(unlocked, StringComparer.OrdinalIgnoreCase);
        var limits = rules.Sites.Where(r => r.IsLimited).OrderBy(r => r.Domain).Select(r => new LimitRow(
            r.Domain, r.DailyLimitMinutes!.Value,
            todayByHost.Where(kv => r.Matches(kv.Key)).Sum(kv => kv.Value.TotalSeconds),
            reached.Contains(r.Domain), open.Contains(r.Domain))).ToList();

        string Local(DateTime utc, string format) => TimeZoneInfo.ConvertTimeFromUtc(utc, zone).ToString(format);

        return new Data(
            Local(nowUtc, "ddd MMM d, h:mm tt"),
            Enumerable.Range(0, Days).Select(i => firstDay.AddDays(i).ToString("yyyy-MM-dd")).ToList(),
            hosts,
            byHost.Select(kv => new[] { kv.Key.Item1, kv.Key.Item2, (int)Math.Round(kv.Value) }).ToList(),
            browsers,
            byBrowser.Select(kv => new[] { kv.Key.Item1, kv.Key.Item2, (int)Math.Round(kv.Value) }).ToList(),
            byHour.Select(kv => new[] { kv.Key.Item1, kv.Key.Item2, (int)Math.Round(kv.Value) }).ToList(),
            limits,
            events.Where(e => e.TimeUtc >= firstDayUtc).OrderByDescending(e => e.TimeUtc)
                  .Select(e => new EventRow(Local(e.TimeUtc, "MMM d, h:mm tt"), DayIndex(e.TimeUtc), e.Kind, e.Domain, e.Detail)).ToList(),
            visits.Where(v => v.StartUtc >= todayUtc).OrderByDescending(v => v.StartUtc).Take(60)
                  .Select(v => new RecentRow(Local(v.StartUtc, "h:mm tt"), v.Browser, v.Host, v.Title, v.Url, Math.Round(v.Duration.TotalSeconds))).ToList());
    }

    public static string Render(Data data)
    {
        // "</" can't appear inside a <script> block; JSON allows "<\/".
        var json = JsonSerializer.Serialize(data, JsonFiles.Compact).Replace("</", "<\\/");
        return Template.Replace("/*DATA*/null", json);
    }

    /// <summary>Gathers everything, writes dashboard.html and returns its path.</summary>
    public static string Write(RuleSet rules, IEnumerable<string> limitReached, IEnumerable<string> unlocked, string? path = null)
    {
        path ??= DefaultPath;
        var now = DateTime.UtcNow;
        Data data;
        using (var history = new HistoryStore(HistoryStore.DefaultPath))
        {
            var events = new EventLog(EventLog.DefaultPath).ReadSince(now.AddDays(-Days - 1));
            data = Collect(history, rules, limitReached, unlocked, events, now);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Render(data));
        return path;
    }

    private const string Template = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>WebBlocker dashboard</title>
<style>
.viz-root {
  color-scheme: light;
  --page: #f9f9f9; --surface-1: #ffffff;
  --text-primary: #191919; --text-secondary: #666666;
  --grid: #e7e7e7; --axis: #c2c2c2; --border: rgba(11,11,11,0.10);
  --series-1: #257de0; --series-2: #f47230; --series-3: #00b894;
  --track: #cce3fd; --warning: #fbb315; --critical: #dc3c3d;
  --on-fill: #ffffff; --hover: rgba(37,125,224,0.08);
}
@media (prefers-color-scheme: dark) {
  :root:where(:not([data-theme="light"])) .viz-root {
    color-scheme: dark;
    --page: #0b0b0b; --surface-1: #191919;
    --text-primary: #efefef; --text-secondary: #9c9c9c;
    --grid: #303030; --axis: #474747; --border: rgba(255,255,255,0.10);
    --series-1: #338ced; --series-2: #e76624; --series-3: #00a888;
    --track: #0e3d7e; --warning: #fbb315; --critical: #dc3c3d;
    --hover: rgba(51,140,237,0.12);
  }
}
* { box-sizing: border-box; }
body { margin: 0; }
.viz-root { min-height: 100vh; background: var(--page); color: var(--text-primary);
  font: 14px/1.45 system-ui, -apple-system, "Segoe UI", sans-serif; padding: 24px; }
.wrap { max-width: 1080px; margin: 0 auto; display: grid; gap: 16px; }
header { display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
h1 { font-size: 20px; margin: 0; font-weight: 600; }
.sub { color: var(--text-secondary); font-size: 13px; }
.ranges { display: inline-flex; border: 1px solid var(--border); border-radius: 8px; overflow: hidden; background: var(--surface-1); }
.ranges button { border: 0; background: none; color: var(--text-primary); font: inherit; padding: 6px 14px; cursor: pointer; }
.ranges button + button { border-left: 1px solid var(--border); }
.ranges button[aria-pressed="true"] { background: var(--hover); font-weight: 600; }
.card { background: var(--surface-1); border: 1px solid var(--border); border-radius: 12px; padding: 16px 18px; min-width: 0; }
.card h2 { font-size: 14px; font-weight: 600; margin: 0 0 2px; }
.card .sub { margin-bottom: 12px; }
.grid2 { display: grid; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr)); gap: 16px; }
.tiles { display: grid; grid-template-columns: 2fr repeat(3, 1fr); gap: 16px; }
@media (max-width: 760px) { .tiles { grid-template-columns: 1fr 1fr; } }
.tile .label { color: var(--text-secondary); font-size: 13px; }
.tile .value { font-size: 24px; font-weight: 600; margin-top: 4px; }
.tile.hero .value { font-size: 48px; line-height: 1.1; }
svg { display: block; width: 100%; height: auto; overflow: visible; }
svg text { fill: var(--text-secondary); font-size: 11px; font-variant-numeric: tabular-nums; }
svg .val { fill: var(--text-primary); }
.tip { position: fixed; pointer-events: none; background: var(--surface-1); color: var(--text-primary);
  border: 1px solid var(--border); border-radius: 8px; padding: 6px 10px; font-size: 12px;
  box-shadow: 0 4px 16px rgba(0,0,0,0.12); display: none; z-index: 10; white-space: nowrap; }
.tip b { font-weight: 600; }
details { margin-top: 10px; }
summary { cursor: pointer; color: var(--text-secondary); font-size: 12px; }
table { width: 100%; border-collapse: collapse; font-size: 13px; }
th, td { text-align: left; padding: 6px 8px; border-bottom: 1px solid var(--grid); vertical-align: top; }
th { color: var(--text-secondary); font-weight: 500; }
td.num, th.num { text-align: right; font-variant-numeric: tabular-nums; white-space: nowrap; }
td.title { max-width: 420px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.seg { display: flex; gap: 2px; height: 28px; margin: 4px 0 10px; }
.seg div { border-radius: 4px; color: var(--on-fill); font-size: 12px; font-weight: 600; line-height: 28px; padding: 0 8px; overflow: hidden; white-space: nowrap; }
.legend { display: flex; gap: 16px; flex-wrap: wrap; font-size: 13px; }
.legend span::before { content: ""; display: inline-block; width: 10px; height: 10px; border-radius: 3px; margin-right: 6px; background: var(--c); vertical-align: -1px; }
.meter { margin: 10px 0 14px; }
.meter .row { display: flex; justify-content: space-between; gap: 8px; font-size: 13px; }
.meter .bar { height: 8px; border-radius: 4px; background: var(--track); margin-top: 6px; overflow: hidden; }
.meter .fill { height: 100%; border-radius: 4px; }
.status { color: var(--text-secondary); font-size: 12px; }
.empty { color: var(--text-secondary); padding: 12px 0; }
</style>
</head>
<body>
<div class="viz-root">
<div class="wrap">
  <header>
    <div>
      <h1>WebBlocker</h1>
      <div class="sub" id="generated"></div>
    </div>
    <div class="ranges" role="group" aria-label="Time range">
      <button data-range="1">Today</button>
      <button data-range="7">7 days</button>
      <button data-range="30">30 days</button>
    </div>
  </header>

  <section class="tiles">
    <div class="card tile hero"><div class="label" id="totalLabel">Time in the browser</div><div class="value" id="total"></div><div class="sub" id="avg"></div></div>
    <div class="card tile"><div class="label">Sites visited</div><div class="value" id="sites"></div></div>
    <div class="card tile"><div class="label">Unlocks</div><div class="value" id="unlocks"></div></div>
    <div class="card tile"><div class="label">Limits used up</div><div class="value" id="reached"></div></div>
  </section>

  <section class="card">
    <h2 id="timeTitle">Time per day</h2>
    <div class="sub" id="timeSub"></div>
    <div id="timeChart"></div>
    <details><summary>Show as table</summary><div id="timeTable"></div></details>
  </section>

  <section class="grid2">
    <div class="card">
      <h2>Top sites</h2>
      <div class="sub">Time with the site in front</div>
      <div id="sitesChart"></div>
      <details><summary>Show as table</summary><div id="sitesTable"></div></details>
    </div>
    <div class="card">
      <h2>Daily limits today</h2>
      <div class="sub">Used so far, out of each site's allowance</div>
      <div id="limits"></div>
      <h2 style="margin-top:18px">Browsers</h2>
      <div class="sub">Share of time</div>
      <div id="browsers"></div>
    </div>
  </section>

  <section class="card">
    <h2>Unlocks and limits</h2>
    <div class="sub">Every time a block was loosened, unlocked or a limit ran out</div>
    <div id="events"></div>
  </section>

  <section class="card">
    <h2>Recent pages today</h2>
    <div class="sub">Latest 60 visits</div>
    <div id="recent"></div>
  </section>
</div>
<div class="tip" id="tip" role="tooltip"></div>
</div>

<script>
const D = /*DATA*/null;
let resizeTimer;
window.addEventListener("resize", () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(render, 150); });
const $ = id => document.getElementById(id);
const tip = $("tip");
const NS = "http://www.w3.org/2000/svg";
let range = 7;

function fmt(sec) {
  sec = Math.round(sec);
  if (sec < 60) return sec + "s";
  const m = Math.round(sec / 60);
  if (m < 60) return m + "m";
  return Math.floor(m / 60) + "h " + String(m % 60).padStart(2, "0") + "m";
}
function esc(s) { return String(s ?? "").replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c])); }
function el(name, attrs, parent) {
  const e = document.createElementNS(NS, name);
  for (const k in attrs) e.setAttribute(k, attrs[k]);
  if (parent) parent.appendChild(e);
  return e;
}
function showTip(evt, html) {
  tip.innerHTML = html; tip.style.display = "block";
  const x = Math.min(evt.clientX + 14, window.innerWidth - tip.offsetWidth - 8);
  tip.style.left = x + "px"; tip.style.top = (evt.clientY + 14) + "px";
}
function hideTip() { tip.style.display = "none"; }
function table(head, rows, numCols) {
  if (!rows.length) return '<div class="empty">Nothing yet.</div>';
  const th = head.map((h, i) => `<th${numCols.includes(i) ? ' class="num"' : ""}>${esc(h)}</th>`).join("");
  const tr = rows.map(r => "<tr>" + r.map((c, i) => `<td${numCols.includes(i) ? ' class="num"' : ""}>${esc(c)}</td>`).join("") + "</tr>").join("");
  return `<table><thead><tr>${th}</tr></thead><tbody>${tr}</tbody></table>`;
}
function dayLabel(i, long) {
  const d = new Date(D.days[i] + "T12:00:00");
  return d.toLocaleDateString(undefined, long ? { weekday: "short", month: "short", day: "numeric" } : { month: "short", day: "numeric" });
}
function niceStep(maxSec) {
  const steps = [60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 14400, 21600, 28800, 43200];
  for (const s of steps) if (maxSec / s <= 4) return s;
  return 43200;
}

// Rounded data-end, square at the baseline.
function colPath(x, y, w, h) {
  const r = Math.min(4, h, w / 2);
  return `M${x},${y + h}V${y + r}Q${x},${y} ${x + r},${y}H${x + w - r}Q${x + w},${y} ${x + w},${y + r}V${y + h}Z`;
}
function barPath(x, y, w, h) {
  const r = Math.min(4, w, h / 2);
  return `M${x},${y}H${x + w - r}Q${x + w},${y} ${x + w},${y + r}V${y + h - r}Q${x + w},${y + h} ${x + w - r},${y + h}H${x}Z`;
}

function columns(target, items) {   // items: [{label, tipLabel, sec}]
  target.innerHTML = "";
  const W = Math.max(320, target.clientWidth), H = 240, L = 48, B = 28, T = 16;
  const svg = el("svg", { viewBox: `0 0 ${W} ${H}`, width: W, height: H, role: "img", "aria-label": "Time chart" }, target);
  const max = Math.max(60, ...items.map(i => i.sec));
  const step = niceStep(max), top = Math.ceil(max / step) * step;
  const y = v => T + (H - T - B) * (1 - v / top);
  for (let v = 0; v <= top; v += step) {
    el("line", { x1: L, x2: W, y1: y(v), y2: y(v), stroke: v === 0 ? "var(--axis)" : "var(--grid)", "stroke-width": 1 }, svg);
    el("text", { x: L - 8, y: y(v) + 4, "text-anchor": "end" }, svg).textContent = fmt(v);
  }
  const band = (W - L) / items.length, w = Math.min(24, band * 0.7);
  const every = Math.ceil(items.length / Math.max(4, Math.floor((W - L) / 56)));
  items.forEach((it, i) => {
    const x = L + band * i + (band - w) / 2;
    if (it.sec > 0) el("path", { d: colPath(x, y(it.sec), w, y(0) - y(it.sec)), fill: "var(--series-1)" }, svg);
    if (i % every === 0 || i === items.length - 1)
      el("text", { x: x + w / 2, y: H - 8, "text-anchor": "middle" }, svg).textContent = it.label;
    const hit = el("rect", { x: L + band * i, y: T, width: band, height: H - T - B, fill: "transparent" }, svg);
    hit.addEventListener("mousemove", e => { hit.setAttribute("fill", "var(--hover)"); showTip(e, `<b>${esc(it.tipLabel)}</b><br>${fmt(it.sec)}`); });
    hit.addEventListener("mouseleave", () => { hit.setAttribute("fill", "transparent"); hideTip(); });
  });
  // Label the tallest column only.
  const best = items.reduce((a, b, i) => b.sec > items[a].sec ? i : a, 0);
  if (items[best].sec > 0) {
    const x = L + band * best + band / 2;
    el("text", { x, y: y(items[best].sec) - 6, "text-anchor": "middle", class: "val" }, svg).textContent = fmt(items[best].sec);
  }
}

function hbars(target, items) {   // items: [{label, sec, share}]
  target.innerHTML = "";
  if (!items.length) { target.innerHTML = '<div class="empty">No browsing recorded in this range.</div>'; return; }
  const W = Math.max(300, target.clientWidth), row = 32, L = Math.min(190, Math.round(W * 0.4)), R = 64, H = items.length * row;
  const svg = el("svg", { viewBox: `0 0 ${W} ${H}`, width: W, height: H, role: "img", "aria-label": "Top sites" }, target);
  const max = Math.max(...items.map(i => i.sec));
  items.forEach((it, i) => {
    const y = i * row, h = Math.min(24, row - 10), w = Math.max(2, (W - L - R) * it.sec / max);
    const maxChars = Math.floor((L - 16) / 7);
    const name = it.label.length > maxChars ? it.label.slice(0, maxChars - 1) + "…" : it.label;
    el("text", { x: L - 12, y: y + row / 2 + 4, "text-anchor": "end", class: "val", style: "font-size:13px" }, svg).textContent = name;
    el("path", { d: barPath(L, y + (row - h) / 2, w, h), fill: "var(--series-1)" }, svg);
    el("text", { x: L + w + 8, y: y + row / 2 + 4, class: "val", style: "font-size:13px" }, svg).textContent = fmt(it.sec);
    const hit = el("rect", { x: 0, y, width: W, height: row, fill: "transparent" }, svg);
    hit.addEventListener("mousemove", e => { hit.setAttribute("fill", "var(--hover)"); showTip(e, `<b>${esc(it.label)}</b><br>${fmt(it.sec)} · ${it.share}% of the time`); });
    hit.addEventListener("mouseleave", () => { hit.setAttribute("fill", "transparent"); hideTip(); });
  });
  el("line", { x1: L, x2: L, y1: 0, y2: H, stroke: "var(--axis)", "stroke-width": 1 }, svg);
}

function render() {
  document.querySelectorAll(".ranges button").forEach(b => b.setAttribute("aria-pressed", String(+b.dataset.range === range)));
  const first = D.days.length - range;
  const inRange = d => d >= first;

  // Tiles
  let total = 0; const siteSec = new Map();
  for (const [d, h, s] of D.hostRows) if (inRange(d)) { total += s; siteSec.set(h, (siteSec.get(h) || 0) + s); }
  $("total").textContent = fmt(total);
  $("totalLabel").textContent = range === 1 ? "Time in the browser today" : `Time in the browser, last ${range} days`;
  $("avg").textContent = range === 1 ? "" : `Daily average ${fmt(total / range)}`;
  $("sites").textContent = siteSec.size.toLocaleString();
  const ev = D.events.filter(e => inRange(e.day));
  $("unlocks").textContent = ev.filter(e => e.kind === "unlock-started").length;
  $("reached").textContent = ev.filter(e => e.kind === "limit-reached").length;

  // Time chart: by hour today, by day otherwise.
  let items;
  if (range === 1) {
    const hours = Array(24).fill(0);
    for (const [d, h, s] of D.hourRows) if (d === D.days.length - 1) hours[h] += s;
    items = hours.map((s, h) => ({ label: h % 12 === 0 ? (h === 0 ? "12a" : "12p") : String(h % 12), tipLabel: `${h % 12 || 12}:00 ${h < 12 ? "am" : "pm"}`, sec: s }));
    $("timeTitle").textContent = "Time by hour today"; $("timeSub").textContent = "By the hour each visit started";
  } else {
    const days = Array(range).fill(0);
    for (const [d, , s] of D.hostRows) if (inRange(d)) days[d - first] += s;
    items = days.map((s, i) => ({ label: dayLabel(first + i), tipLabel: dayLabel(first + i, true), sec: s }));
    $("timeTitle").textContent = "Time per day"; $("timeSub").textContent = `Last ${range} days`;
  }
  columns($("timeChart"), items);
  $("timeTable").innerHTML = table([range === 1 ? "Hour" : "Day", "Time"], items.map(i => [i.tipLabel, fmt(i.sec)]), [1]);

  // Top sites
  const top = [...siteSec.entries()].sort((a, b) => b[1] - a[1]);
  const siteItems = top.slice(0, 12).map(([h, s]) => ({ label: D.hosts[h], sec: s, share: total ? Math.round(100 * s / total) : 0 }));
  hbars($("sitesChart"), siteItems);
  $("sitesTable").innerHTML = table(["Site", "Time", "Share"], top.map(([h, s]) => [D.hosts[h], fmt(s), (total ? Math.round(100 * s / total) : 0) + "%"]), [1, 2]);

  // Limits (always today)
  $("limits").innerHTML = D.limits.length ? D.limits.map(l => {
    const pct = Math.min(100, 100 * l.usedSeconds / (l.limitMinutes * 60));
    const state = l.unlocked ? ["var(--series-1)", "◔ Unlocked for now"]
      : l.reached || pct >= 100 ? ["var(--critical)", "✕ Used up, blocked until 6 AM"]
      : pct >= 80 ? ["var(--warning)", "⚠ Almost used up"] : ["var(--series-1)", "✓ On track"];
    return `<div class="meter"><div class="row"><span>${esc(l.domain)}</span><span>${fmt(l.usedSeconds)} of ${fmt(l.limitMinutes * 60)}</span></div>
      <div class="bar" role="img" aria-label="${esc(l.domain)}: ${Math.round(pct)}% used"><div class="fill" style="width:${pct}%;background:${state[0]}"></div></div>
      <div class="status">${state[1]}</div></div>`;
  }).join("") : '<div class="empty">No daily limits set. Try: webblocker add youtube.com --limit 30</div>';

  // Browsers: tall segmented bar, fixed color per browser.
  const bSec = D.browsers.map(() => 0);
  for (const [d, b, s] of D.browserRows) if (inRange(d)) bSec[b] += s;
  const bTotal = bSec.reduce((a, b) => a + b, 0);
  const order = ["Chrome", "Firefox", "Opera", "Edge", "Brave"];
  const colorOf = name => ({ Chrome: "var(--series-1)", Firefox: "var(--series-2)", Opera: "var(--series-3)" }[name] || "var(--text-secondary)");
  const parts = D.browsers.map((n, i) => ({ n, s: bSec[i] })).filter(p => p.s > 0).sort((a, b) => order.indexOf(a.n) - order.indexOf(b.n));
  $("browsers").innerHTML = bTotal ? `<div class="seg" role="img" aria-label="${parts.map(p => `${p.n} ${Math.round(100 * p.s / bTotal)}%`).join(", ")}">${
      parts.map(p => { const pct = 100 * p.s / bTotal; return `<div style="flex:${p.s};background:${colorOf(p.n)}" title="${p.n}: ${fmt(p.s)} (${Math.round(pct)}%)">${pct >= 12 ? Math.round(pct) + "%" : ""}</div>`; }).join("")
    }</div><div class="legend">${parts.map(p => `<span style="--c:${colorOf(p.n)}">${p.n}</span>`).join("")}</div>
    <details><summary>Show as table</summary>${table(["Browser", "Time", "Share"], parts.map(p => [p.n, fmt(p.s), Math.round(100 * p.s / bTotal) + "%"]), [1, 2])}</details>`
    : '<div class="empty">No browsing recorded in this range.</div>';

  // Events
  const kindName = { "challenge-passed": "Challenge typed", "change-applied": "Change applied", "unlock-started": "Unlock started",
                     "unlock-ended": "Unlock ended", "cancelled": "Cancelled", "limit-reached": "Limit used up", "synced": "Synced" };
  $("events").innerHTML = table(["When", "What", "Site", "Detail"], ev.map(e => [e.time, kindName[e.kind] || e.kind, e.domain || "", e.detail]), []);

  // Recent pages
  $("recent").innerHTML = D.recent.length
    ? `<table><thead><tr><th>Time</th><th>Site</th><th>Page</th><th>Browser</th><th class="num">Time spent</th></tr></thead><tbody>${
        D.recent.map(r => `<tr><td>${esc(r.time)}</td><td>${esc(r.host)}</td><td class="title" title="${esc(r.url)}">${esc(r.title || r.url)}</td><td>${esc(r.browser)}</td><td class="num">${fmt(r.seconds)}</td></tr>`).join("")
      }</tbody></table>`
    : '<div class="empty">Nothing yet today.</div>';
}

$("generated").textContent = "Updated " + D.generated + " · reopen from the tray menu to refresh";
document.querySelectorAll(".ranges button").forEach(b => b.addEventListener("click", () => { range = +b.dataset.range; render(); }));
render();
</script>
</body>
</html>
""";
}
