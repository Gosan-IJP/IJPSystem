namespace IJPSystem.Platform.Infrastructure.Diagnostics.LogReport;

/// <summary>
/// 리포트 HTML. 외부 파일·CDN 없이 혼자 열린다. 데이터는 <c>/*__DATA__*/null</c> 자리에 JSON 으로 들어간다.
/// 차트는 SVG 를 직접 그린다 — 라이브러리를 들이면 오프라인 PC 에서 빈 화면이 된다.
///
/// <para>그림은 HMI 가 아니라 브라우저가 그린다(2026-09-14). 제어 PC 는 Skia 글꼴 경로가 깨져 있고
/// x86 주소공간도 빠듯해, 차트를 HMI 프로세스 안에 들이지 않는다.</para>
/// </summary>
internal static class LogReportTemplate
{
    public const string Html = """"
<!doctype html>
<html lang="ko">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>PULSE 로그 리포트</title>
<style>
:root{
  --ground:#F3F5F7; --surface:#FFFFFF; --ink:#15202B; --muted:#5A6B7B; --line:#DDE3E8; --soft:#EEF2F5;
  --accent:#0E7C74; --accent-soft:#D9F0EC;
  --bad:#B42318; --bad-soft:#FDE8E6; --warn:#A15C07; --warn-soft:#FDF1DC;
  --ok:#0B7A43; --ok-soft:#DDF3E6; --info:#1F5C99; --info-soft:#E1ECF7;
  --s1:#0E7C74; --s2:#C2410C; --s3:#6D5BD0;
  --mono:"Cascadia Mono",Consolas,"D2Coding",monospace;
  --sans:"Pretendard","Malgun Gothic","Apple SD Gothic Neo","Segoe UI",sans-serif;
}
@media (prefers-color-scheme: dark){ :root:not([data-theme="light"]){
  --ground:#0D1318; --surface:#141C23; --ink:#E4EBF1; --muted:#8FA1B1; --line:#25313B; --soft:#1A242D;
  --accent:#3CCFBF; --accent-soft:#12302E;
  --bad:#F97066; --bad-soft:#3A1715; --warn:#F5B454; --warn-soft:#33250F;
  --ok:#47CD89; --ok-soft:#10301F; --info:#7CB4EE; --info-soft:#132A40;
  --s1:#3CCFBF; --s2:#FB923C; --s3:#A594F9;
}}
:root[data-theme="dark"]{
  --ground:#0D1318; --surface:#141C23; --ink:#E4EBF1; --muted:#8FA1B1; --line:#25313B; --soft:#1A242D;
  --accent:#3CCFBF; --accent-soft:#12302E;
  --bad:#F97066; --bad-soft:#3A1715; --warn:#F5B454; --warn-soft:#33250F;
  --ok:#47CD89; --ok-soft:#10301F; --info:#7CB4EE; --info-soft:#132A40;
  --s1:#3CCFBF; --s2:#FB923C; --s3:#A594F9;
}
*{box-sizing:border-box}
body{margin:0;background:var(--ground);color:var(--ink);font:14px/1.55 var(--sans);padding-inline:16px}
.wrap{max-width:1240px;margin:0 auto;padding-block:28px 60px;display:grid;gap:22px}
h1{font-size:22px;margin:0;letter-spacing:-.01em}
h2{font-size:15px;margin:0 0 12px;letter-spacing:.02em;text-wrap:balance}
.sub{color:var(--muted);font-size:13px}
.num{font-variant-numeric:tabular-nums}
.mono{font-family:var(--mono);font-size:12.5px}
header{display:flex;flex-wrap:wrap;gap:14px 28px;align-items:end;justify-content:space-between}
.chips{display:flex;flex-wrap:wrap;gap:8px}
.chip{display:inline-flex;gap:6px;align-items:baseline;padding:4px 10px;border-radius:999px;background:var(--surface);border:1px solid var(--line);font-size:12.5px}
.chip b{font-variant-numeric:tabular-nums}
.chip.Fatal,.chip.Error{color:var(--bad)} .chip.Warning{color:var(--warn)} .chip.Success{color:var(--ok)}
section.card{background:var(--surface);border:1px solid var(--line);border-radius:10px;padding:18px 20px}
.grid3{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,360px),1fr));gap:22px}
.findings{display:grid;gap:8px}
.f{display:grid;grid-template-columns:auto 1fr auto;gap:4px 12px;align-items:start;padding:10px 12px;border-radius:8px;background:var(--soft)}
.f .tag{font-size:11px;font-weight:700;letter-spacing:.06em;padding:2px 8px;border-radius:4px;white-space:nowrap}
.f.bad .tag{background:var(--bad-soft);color:var(--bad)} .f.warn .tag{background:var(--warn-soft);color:var(--warn)}
.f.ok .tag{background:var(--ok-soft);color:var(--ok)} .f.info .tag{background:var(--info-soft);color:var(--info)}
.f .title{font-weight:600} .f .detail{grid-column:2/4;color:var(--muted);font-size:13px;white-space:pre-wrap;word-break:break-word}
.f .time{color:var(--muted);font-size:12px}
.scroll{overflow-x:auto}
table{border-collapse:collapse;width:100%;font-size:13px}
th{text-align:left;color:var(--muted);font-weight:600;font-size:12px;padding:6px 8px;border-bottom:1px solid var(--line);white-space:nowrap}
td{padding:6px 8px;border-bottom:1px solid var(--line);vertical-align:top}
tr:last-child td{border-bottom:0}
.pill{display:inline-block;font-size:11.5px;padding:1px 8px;border-radius:999px;white-space:nowrap}
.pill.ok{background:var(--ok-soft);color:var(--ok)} .pill.bad{background:var(--bad-soft);color:var(--bad)} .pill.warn{background:var(--warn-soft);color:var(--warn)}
.bar{position:relative;height:14px;min-width:120px;background:var(--soft);border-radius:3px}
.bar i{position:absolute;inset:0 auto 0 0;background:var(--accent);border-radius:3px;opacity:.85}
.bar u{position:absolute;top:-2px;bottom:-2px;width:2px;background:var(--s2);text-decoration:none}
.lvl{font-size:11px;font-weight:700;letter-spacing:.04em}
.lvl.Fatal,.lvl.Error{color:var(--bad)} .lvl.Warning{color:var(--warn)} .lvl.Info,.lvl.Success{color:var(--accent)}
.msg{white-space:pre-wrap;word-break:break-word}
.toolbar{display:flex;flex-wrap:wrap;gap:8px;align-items:center;margin-bottom:10px}
button.flt{font:inherit;font-size:12.5px;padding:4px 10px;border-radius:6px;border:1px solid var(--line);background:var(--surface);color:var(--ink);cursor:pointer}
button.flt[aria-pressed="true"]{background:var(--accent-soft);border-color:var(--accent);color:var(--accent)}
button.flt:focus-visible,input:focus-visible{outline:2px solid var(--accent);outline-offset:1px}
input[type=search]{font:inherit;font-size:13px;padding:5px 10px;border-radius:6px;border:1px solid var(--line);background:var(--surface);color:var(--ink);min-width:0;flex:1 1 200px}
.ev-boot td{background:var(--info-soft)} .ev-run-start td,.ev-run-end td{background:var(--accent-soft)}
svg text{fill:var(--muted);font-size:11px;font-family:var(--sans)}
svg .grid{stroke:var(--line)} svg .axis{stroke:var(--line)}
.legend{display:flex;flex-wrap:wrap;gap:14px;font-size:12px;color:var(--muted);margin-top:4px}
.legend span::before{content:"";display:inline-block;width:14px;height:3px;border-radius:2px;margin-right:6px;vertical-align:middle;background:var(--c)}
.empty{color:var(--muted);font-size:13px;padding:10px 0}
.note{color:var(--muted);font-size:12px;margin-top:8px}
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div>
      <h1>PULSE 로그 리포트</h1>
      <div class="sub num" id="period"></div>
    </div>
    <div class="chips" id="levels"></div>
  </header>

  <section class="card">
    <h2>점검</h2>
    <div class="findings" id="findings"></div>
  </section>

  <div class="grid3">
    <section class="card">
      <h2>메모리 (x86 주소공간)</h2>
      <div id="memChart"></div>
      <div class="note">최대연속이 수백 MB 로 내려가면 큰 이미지 할당이 실패합니다. 64bit 개발 PC 기록은 뺍니다.</div>
    </section>
    <section class="card">
      <h2>메니스커스 압력</h2>
      <div id="meniChart"></div>
      <div class="note">채운 점 = 장비 RUN, 빈 점 = STOP (장비가 되돌려 준 실제 상태)</div>
    </section>
    <section class="card">
      <h2>글라스 정렬 보정량</h2>
      <div id="alignChart"></div>
      <div class="note">정렬이 끝날 때 적용한 이동·회전량. 커지는 추세면 스테이지·교정을 의심합니다.</div>
    </section>
  </div>

  <section class="card">
    <h2 id="alarmTitle">알람 통계</h2>
    <div class="sub" id="alarmSummary" style="margin:-6px 0 12px"></div>
    <div id="alarmDaily"></div>
    <div class="scroll" id="alarmCodes" style="margin-top:14px"></div>
    <div class="note">해제 시간 = 발생부터 RESET 으로 해제될 때까지(사람이 조치한 시간 포함). 해제 기록이 없는 건은 시간 통계에서 뺍니다.</div>
  </section>

  <section class="card">
    <h2>자동 운전</h2>
    <div class="scroll" id="runs"></div>
  </section>

  <section class="card">
    <h2>시퀀스 단계 시간</h2>
    <div class="toolbar"><button class="flt" id="stepToggle" aria-pressed="false">0.05s 미만 단계도 보기</button><span class="sub" id="stepHidden"></span></div>
    <div class="scroll" id="steps"></div>
    <div class="note">막대 = 평균, 주황 눈금 = 최대. 완료된 단계만 셉니다.</div>
  </section>

  <section class="card">
    <h2>경고·오류 묶음</h2>
    <div class="note" style="margin:-6px 0 10px">숫자만 다른 같은 문장은 한 줄로 묶었습니다.</div>
    <div class="scroll" id="groups"></div>
  </section>

  <section class="card">
    <h2>타임라인</h2>
    <div class="toolbar" id="tlBar"></div>
    <div class="scroll" id="timeline"></div>
  </section>

  <div class="sub" id="footer"></div>
</div>

<script>
const DATA = /*__DATA__*/null;
const $ = id => document.getElementById(id);
const esc = s => String(s ?? "").replace(/[&<>"]/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;" }[c]));
const toDate = s => new Date(s);
const multiDay = DATA.from && DATA.from.slice(0,10) !== DATA.to.slice(0,10);
const fmtT = s => { if (!s) return "-"; const t = s.slice(11,19); return multiDay ? s.slice(5,10) + " " + t : t; };
const fmtSec = v => v == null ? "-" : v >= 3600 ? (v/3600).toFixed(1) + "시간" : v >= 60 ? (v/60).toFixed(1) + "분" : v.toFixed(v < 10 ? 2 : 1) + "s";

// ── 머리 ──
$("period").textContent = DATA.lineCount
  ? `${DATA.machine ? DATA.machine + " · " : ""}${DATA.from.slice(0,10)} ${DATA.from.slice(11,19)} ~ ${multiDay ? DATA.to.slice(0,10) + " " : ""}${DATA.to.slice(11,19)} · ${DATA.lineCount.toLocaleString()}줄 · ${DATA.files.join(", ")}`
  : "로그 줄이 없습니다.";
const lvOrder = ["Fatal","Error","Warning","Success","Info","Debug"];
$("levels").innerHTML = Object.entries(DATA.levels)
  .sort((a,b) => lvOrder.indexOf(a[0]) - lvOrder.indexOf(b[0]))
  .map(([k,v]) => `<span class="chip ${esc(k)}">${esc(k)} <b>${v.toLocaleString()}</b></span>`).join("");
$("footer").textContent = `생성 ${DATA.generatedAt.replace("T"," ").slice(0,19)} · Tools/LogReport`;

// ── 점검 ──
const sevLabel = { bad:"조치 필요", warn:"확인", info:"참고", ok:"정상" };
$("findings").innerHTML = DATA.findings.length ? DATA.findings.map(f => `
  <div class="f ${f.severity}">
    <span class="tag">${sevLabel[f.severity] ?? f.severity}</span>
    <span class="title">${esc(f.title)}</span>
    <span class="time num">${f.time ? fmtT(f.time) : ""}</span>
    <span class="detail">${esc(f.detail)}</span>
  </div>`).join("") : `<div class="empty">점검할 항목을 찾지 못했습니다.</div>`;

// ── 선 차트 (SVG) ──
function niceTicks(min, max, n = 5) {
  if (min === max) { min -= 1; max += 1; }
  const span = max - min, raw = span / n, mag = Math.pow(10, Math.floor(Math.log10(raw)));
  const step = [1,2,2.5,5,10].map(m => m*mag).find(s => span / s <= n) ?? 10*mag;
  const lo = Math.floor(min/step)*step, hi = Math.ceil(max/step)*step, out = [];
  for (let v = lo; v <= hi + step*1e-9; v += step) out.push(+v.toFixed(10));
  return out;
}
function lineChart(el, series, opt = {}) {
  const pts = series.flatMap(s => s.points);
  if (!pts.length) { el.innerHTML = `<div class="empty">${esc(opt.empty ?? "기록 없음")}</div>`; return; }
  const W = 760, H = 240, L = 58, R = 14, T = 12, B = 30;
  const ts = pts.map(p => p.t.getTime()), t0 = Math.min(...ts), t1 = Math.max(...ts) || t0 + 1;
  const ys = pts.map(p => p.v); if (opt.zero) ys.push(0);
  const yt = niceTicks(Math.min(...ys), Math.max(...ys)), y0 = yt[0], y1 = yt[yt.length-1];
  const X = t => L + (t1 === t0 ? (W-L-R)/2 : (t - t0) / (t1 - t0) * (W-L-R));
  const Y = v => T + (1 - (v - y0) / (y1 - y0 || 1)) * (H-T-B);
  let g = "";
  for (const v of yt) g += `<line class="grid" x1="${L}" x2="${W-R}" y1="${Y(v)}" y2="${Y(v)}"/><text x="${L-8}" y="${Y(v)+4}" text-anchor="end">${v.toLocaleString()}</text>`;
  const nx = 6;
  for (let i = 0; i <= nx; i++) {
    const t = t0 + (t1 - t0) * i / nx, d = new Date(t);
    const lab = (multiDay ? `${d.getMonth()+1}/${d.getDate()} ` : "") + d.toTimeString().slice(0,5);
    g += `<text x="${X(t)}" y="${H-8}" text-anchor="${i===0?"start":i===nx?"end":"middle"}">${lab}</text>`;
  }
  if (opt.unit) g += `<text x="${L-8}" y="${T-2}" text-anchor="end">${esc(opt.unit)}</text>`;
  const gapMs = opt.gapMs ?? 30*60*1000;
  for (const s of series) {
    let d = "", prev = null;
    for (const p of s.points) {
      const t = p.t.getTime();
      d += (prev === null || t - prev > gapMs ? "M" : "L") + X(t).toFixed(1) + "," + Y(p.v).toFixed(1);
      prev = t;
    }
    g += `<path d="${d}" fill="none" stroke="${s.color}" stroke-width="1.8" stroke-linejoin="round" ${s.dash ? 'stroke-dasharray="5 4"' : ""}/>`;
    if (s.dots) for (const p of s.points) {
      const filled = s.dotFill ? s.dotFill(p) : true;
      g += `<circle cx="${X(p.t.getTime())}" cy="${Y(p.v)}" r="3" fill="${filled ? s.color : "var(--surface)"}" stroke="${s.color}" stroke-width="1.4"><title>${fmtT(p.iso)} · ${p.v}${opt.unit ? " " + opt.unit : ""}</title></circle>`;
    }
  }
  el.innerHTML = `<svg viewBox="0 0 ${W} ${H}" width="100%" role="img" aria-label="${esc(opt.label ?? "")}">${g}</svg>
    <div class="legend">${series.map(s => `<span style="--c:${s.color}">${esc(s.name)}</span>`).join("")}</div>`;
}
const P = (arr, key) => arr.map(p => ({ t: toDate(p.t), v: p[key], iso: p.t, raw: p }));

const mem = DATA.memory.filter(p => p.contig < 8192);
lineChart($("memChart"), [
  { name: "사용", color: "var(--s1)", points: P(mem, "used"), dots: mem.length < 80 },
  { name: "최대연속 여유", color: "var(--s2)", points: P(mem, "contig"), dots: mem.length < 80 },
], { unit: "MB", zero: true, label: "메모리 추이", empty: "x86 메모리 기록([MEM]) 없음" });

lineChart($("meniChart"), [
  { name: "현재 PV", color: "var(--s1)", points: P(DATA.meniscus, "pv"), dots: true, dotFill: p => p.raw.run },
  { name: "설정 SV", color: "var(--s3)", points: P(DATA.meniscus, "sv"), dash: true },
], { unit: "Pa", zero: true, label: "메니스커스 압력", empty: "메니스커스 추이 기록 없음" });

lineChart($("alignChart"), [
  { name: "ΔX (µm)", color: "var(--s1)", points: DATA.align.filter(a => a.dx != null).map(a => ({ t: toDate(a.t), v: +(a.dx*1000).toFixed(1), iso: a.t })), dots: true },
  { name: "ΔY (µm)", color: "var(--s2)", points: DATA.align.filter(a => a.dy != null).map(a => ({ t: toDate(a.t), v: +(a.dy*1000).toFixed(1), iso: a.t })), dots: true },
  { name: "회전 (m°)", color: "var(--s3)", points: DATA.align.filter(a => a.rot != null).map(a => ({ t: toDate(a.t), v: +(a.rot*1000).toFixed(1), iso: a.t })), dots: true },
], { zero: true, gapMs: 1e15, label: "정렬 보정량", empty: "정렬 완료 기록 없음" });

// ── 알람 통계 ──
(function renderAlarms() {
  const a = DATA.alarms;
  if (!a) {
    $("alarmSummary").textContent = "알람 이력 DB(AlarmHistory.db)를 찾지 못했습니다.";
    $("alarmDaily").innerHTML = ""; return;
  }
  $("alarmTitle").textContent = `알람 통계 · 최근 ${a.days}일`;
  $("alarmSummary").textContent = `${a.since.slice(0,10)} ~ ${a.until.slice(0,10)} · ${a.total.toLocaleString()}건 · ${a.codes.length}종` +
    (a.uncleared ? ` · 해제 기록 없음 ${a.uncleared}건` : "");
  if (!a.total) { $("alarmDaily").innerHTML = `<div class="empty">이 기간에 알람이 없습니다.</div>`; return; }

  // 일자별 누적 막대 — 수준별 색. 빈 날도 자리를 차지해 "0건" 이 보인다.
  const W = 1180, H = 200, L = 40, R = 10, T = 10, B = 26;
  const days = a.daily, n = days.length;
  const tot = d => d.fatal + d.error + d.warning + d.other;
  const yt = niceTicks(0, Math.max(1, ...days.map(tot)), 4), y1 = yt[yt.length-1];
  const bw = (W - L - R) / n, Y = v => T + (1 - v / y1) * (H - T - B);
  const layers = [["fatal","var(--bad)","Fatal"],["error","var(--s2)","Error"],["warning","var(--warn)","Warning"],["other","var(--info)","기타"]];
  let g = "";
  for (const v of yt) g += `<line class="grid" x1="${L}" x2="${W-R}" y1="${Y(v)}" y2="${Y(v)}"/><text x="${L-6}" y="${Y(v)+4}" text-anchor="end">${v}</text>`;
  const every = Math.ceil(n / 15);
  days.forEach((d, i) => {
    let acc = 0;
    const x = L + i * bw + bw * 0.15, w = Math.max(1, bw * 0.7);
    for (const [k, c] of layers) {
      if (!d[k]) continue;
      g += `<rect x="${x.toFixed(1)}" y="${Y(acc + d[k]).toFixed(1)}" width="${w.toFixed(1)}" height="${(Y(acc) - Y(acc + d[k])).toFixed(1)}" fill="${c}"><title>${d.date} · ${k} ${d[k]}건</title></rect>`;
      acc += d[k];
    }
    if (i % every === 0 || i === n - 1)
      g += `<text x="${(L + i * bw + bw / 2).toFixed(1)}" y="${H-8}" text-anchor="middle">${d.date.slice(5).replace("-", "/")}</text>`;
  });
  $("alarmDaily").innerHTML = `<svg viewBox="0 0 ${W} ${H}" width="100%" role="img" aria-label="일자별 알람 수">${g}</svg>
    <div class="legend">${layers.map(([,c,l]) => `<span style="--c:${c}">${l}</span>`).join("")}</div>`;

  // 파레토 — 많이 뜬 순, 누적 비율. 위 몇 줄만 고쳐도 대부분이 사라지는지 보인다.
  const maxC = a.codes[0].count;
  let cum = 0;
  $("alarmCodes").innerHTML = `<table>
    <thead><tr><th>코드</th><th>이름</th><th>수준</th><th class="num">횟수</th><th style="width:22%"></th><th class="num">누적</th><th class="num">평균 해제</th><th class="num">최대 해제</th><th>마지막</th></tr></thead>
    <tbody>${a.codes.map(c => { cum += c.count; return `<tr>
      <td class="mono">${esc(c.code)}</td><td>${esc(c.name)}</td><td class="lvl ${esc(c.severity)}">${esc(c.severity)}</td>
      <td class="num">${c.count}</td>
      <td><div class="bar"><i style="width:${(c.count / maxC * 100).toFixed(1)}%"></i></div></td>
      <td class="num">${Math.round(cum / a.total * 100)}%</td>
      <td class="num">${fmtSec(c.avgClearSec)}</td><td class="num">${fmtSec(c.maxClearSec)}</td>
      <td class="num">${c.last.slice(5,16).replace("T"," ")}</td>
    </tr>`; }).join("")}</tbody></table>`;
})();

// ── 운전 ──
const outcomePill = o => `<span class="pill ${o === "완료" ? "ok" : /중단|실패|타임아웃/.test(o) ? "bad" : "warn"}">${esc(o)}</span>`;
$("runs").innerHTML = DATA.runs.length ? `<table>
  <thead><tr><th>운전 번호</th><th>시작</th><th>결과</th><th class="num">총 시간</th><th class="num">사이클</th><th>레시피 · 모드</th><th class="num">경고</th><th class="num">오류</th><th>실패 단계</th></tr></thead>
  <tbody>${DATA.runs.map(r => `<tr>
    <td class="mono">${esc(r.id)}</td><td class="num">${fmtT(r.start)}</td><td>${outcomePill(r.outcome)}</td>
    <td class="num">${fmtSec(r.totalSec)}</td><td class="num">${r.cycles ?? "-"}</td>
    <td>${esc(r.recipe ?? "-")}${r.mode ? ` · ${esc(r.mode)}` : ""}</td>
    <td class="num">${r.warnings || ""}</td><td class="num">${r.errors || ""}</td><td class="mono">${esc(r.failStep ?? "")}</td>
  </tr>`).join("")}</tbody></table>` : `<div class="empty">자동 운전 기록([RUN] ▶) 없음</div>`;

// ── 단계 ──
// "…Done" 같은 확인 단계는 0초라 표만 길게 만든다 — 실패·취소가 있으면 짧아도 보인다.
const maxStep = Math.max(0.01, ...DATA.steps.map(s => s.max));
let showShort = false;
function renderSteps() {
  const isShort = s => s.max < 0.05 && !s.failed && !s.canceled;
  const rows = DATA.steps.filter(s => showShort || !isShort(s));
  const hidden = DATA.steps.length - rows.length;
  $("stepHidden").textContent = hidden ? `짧은 단계 ${hidden}개 숨김` : "";
  $("steps").innerHTML = DATA.steps.length ? `<table>
    <thead><tr><th>시퀀스</th><th class="num">No</th><th>단계</th><th class="num">횟수</th><th class="num">평균</th><th class="num">최대</th><th style="width:40%"></th><th class="num">실패/취소</th></tr></thead>
    <tbody>${rows.map(s => `<tr>
      <td class="sub">${esc(s.seq)}</td><td class="num">${s.number}</td><td class="mono">${esc(s.step.replace(/^Step_/, ""))}</td>
      <td class="num">${s.count}</td><td class="num">${fmtSec(s.avg)}</td><td class="num">${fmtSec(s.max)}</td>
      <td><div class="bar" title="평균 ${s.avg}s · 최대 ${s.max}s"><i style="width:${(s.avg/maxStep*100).toFixed(1)}%"></i><u style="left:calc(${(s.max/maxStep*100).toFixed(1)}% - 1px)"></u></div></td>
      <td class="num">${s.failed || s.canceled ? `<span class="lvl Error">${s.failed || 0}</span> / ${s.canceled}` : ""}</td>
    </tr>`).join("")}</tbody></table>` : `<div class="empty">시퀀스 단계 기록 없음</div>`;
}
$("stepToggle").addEventListener("click", ev => {
  showShort = !showShort; ev.currentTarget.setAttribute("aria-pressed", showShort); renderSteps();
});
renderSteps();

// ── 묶음 ──
$("groups").innerHTML = DATA.groups.length ? `<table>
  <thead><tr><th>수준</th><th>태그</th><th class="num">횟수</th><th>처음</th><th>마지막</th><th>마지막 문장</th></tr></thead>
  <tbody>${DATA.groups.map(g => `<tr>
    <td class="lvl ${g.level}">${g.level}</td><td class="mono">${esc(g.tag)}</td><td class="num">${g.count}</td>
    <td class="num">${fmtT(g.first)}</td><td class="num">${fmtT(g.last)}</td><td class="msg">${esc(g.sample)}</td>
  </tr>`).join("")}</tbody></table>` : `<div class="empty">경고·오류가 없습니다.</div>`;

// ── 타임라인 ──
const filters = [["all","전체"],["problem","경고·오류"],["run","운전"],["boot","기동"]];
let curFilter = "all", query = "";
$("tlBar").innerHTML = filters.map(([k,l]) => `<button class="flt" data-k="${k}" aria-pressed="${k===curFilter}">${l}</button>`).join("")
  + `<input type="search" id="tlQ" placeholder="검색 — 태그·문장·운전 번호" aria-label="타임라인 검색">`;
function renderTimeline() {
  const q = query.trim().toLowerCase();
  const rows = DATA.timeline.filter(e =>
    (curFilter === "all" || (curFilter === "problem" && e.kind === "level") || (curFilter === "run" && e.kind.startsWith("run")) || (curFilter === "boot" && e.kind === "boot")) &&
    (!q || (e.msg + " " + e.tag + " " + (e.run ?? "")).toLowerCase().includes(q)));
  $("timeline").innerHTML = (DATA.timelineTruncated ? `<div class="note" style="margin:0 0 8px">항목이 많아 최근 ${DATA.timeline.length}개만 담았습니다.</div>` : "")
    + (rows.length ? `<table><thead><tr><th>시각</th><th>수준</th><th>문장</th><th>운전</th></tr></thead><tbody>${rows.map(e => `
      <tr class="ev-${e.kind}"><td class="num" style="white-space:nowrap">${fmtT(e.t)}</td><td class="lvl ${e.level}">${e.level}</td>
      <td class="msg">${esc(e.msg)}</td><td class="mono">${esc(e.run ?? "")}</td></tr>`).join("")}</tbody></table>`
      : `<div class="empty">조건에 맞는 항목이 없습니다.</div>`);
}
$("tlBar").addEventListener("click", ev => {
  const b = ev.target.closest("button.flt"); if (!b) return;
  curFilter = b.dataset.k;
  $("tlBar").querySelectorAll("button.flt").forEach(x => x.setAttribute("aria-pressed", x === b));
  renderTimeline();
});
$("tlQ").addEventListener("input", ev => { query = ev.target.value; renderTimeline(); });
renderTimeline();
</script>
</body>
</html>
"""";
}
