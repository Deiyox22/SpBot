using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The resource map (http://localhost:5050/harvest): the world's maps with their resources (data/alea-harvest.json and what the server said),
/// the harvest round the bot goes round, and a route the player draws by clicking maps, saved in the bot's settings (HarvestRoute).
/// </summary>
internal static class HarvestMap
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Every map with resources, its position and how many of each resource it has; the world's maps for the background.</summary>
    public static string WorldJson()
    {
        var places = Travel.Places().ToList();
        var maps = new List<object>();
        foreach (var (map, place) in places)
        {
            var items = new Dictionary<int, double>();
            foreach (var spot in HarvestBook.On(map))
            {
                foreach (var item in spot.Items)
                {
                    items[item] = items.GetValueOrDefault(item) + (1.0 / spot.Items.Length);
                }
            }

            if (items.Count > 0)
            {
                maps.Add(new object[] { map, place.X, place.Y, place.World, place.Sub, place.Outdoor ? 1 : 0, items.ToDictionary(i => i.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), i => Math.Round(i.Value, 1)) });
            }
        }

        // The world maps' pictures (where map 0,0 is, a map's size in pixels, the tiles of each zoom), as harvest.py wrote them.
        JsonElement? worlds = null;
        try
        {
            using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-harvest.json")));
            if (file.RootElement.TryGetProperty("worlds", out var w))
            {
                worlds = w.Clone();
            }
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
        }

        var grid = places.Where(p => p.Place.Outdoor).Select(p => (p.Place.X, p.Place.Y, p.Place.World)).Distinct().Select(p => new[] { p.X, p.Y, p.World });
        return JsonSerializer.Serialize(new
        {
            jobs = HarvestBook.Jobs.ToDictionary(j => j.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), j => j.Value),
            resources = HarvestBook.Resources.Where(h => h.Name.Length > 0).OrderBy(h => h.Job).ThenBy(h => h.Level).Select(h => new { item = h.Item, name = h.Name, job = h.Job, level = h.Level }),
            subs = HarvestBook.Subs.ToDictionary(s => s.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), s => new { name = s.Value.Name, level = s.Value.Level }),
            maps,
            grid,
            worlds,
            tiles = TilesFolder() is not null,
        }, Json);
    }

    /// <summary>The client's world map pictures (d3worldmap, next to Client), or null when not found.</summary>
    private static string? TilesFolder()
    {
        var near = AleaFolder.Content is { } content ? Path.GetFullPath(Path.Combine(content, "..", "..", "d3worldmap")) : null;
        var usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alea", "d3worldmap");
        return new[] { near, usual }.FirstOrDefault(d => d is not null && Directory.Exists(d));
    }

    /// <summary>One tile of a world map's picture: /harvest/tile/1/0.6/12.jpg. Null when there is none.</summary>
    public static byte[]? Tile(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5 || TilesFolder() is not { } folder || !parts[2].All(char.IsDigit) || !parts[3].All(c => char.IsDigit(c) || c == '.')
            || !parts[4].EndsWith(".jpg", StringComparison.Ordinal) || !parts[4][..^4].All(char.IsDigit) || parts[3].Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var file = Path.Combine(folder, parts[2], parts[3], parts[4]);
        return File.Exists(file) ? File.ReadAllBytes(file) : null;
    }

    /// <summary>Where a bot is and what it does in the harvest mode.</summary>
    public static string BotJson(BotHub.Slot? slot) => slot is null ? "null" : JsonSerializer.Serialize(new
    {
        id = slot.Id,
        name = slot.Name,
        map = slot.Current.Map,
        mode = slot.Settings.Mode,
        jobs = slot.Settings.HarvestJobs,
        item = slot.Settings.HarvestItem,
        items = slot.Settings.HarvestItem != 0 && !slot.Settings.HarvestItems.Contains(slot.Settings.HarvestItem) ? [.. slot.Settings.HarvestItems, slot.Settings.HarvestItem] : slot.Settings.HarvestItems,
        jobLevels = slot.JobLevels.ToDictionary(j => j.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), j => j.Value),
        route = slot.Settings.HarvestRoute,
        tour = slot.HarvestTour,
        target = slot.HarvestTarget,
        zone = slot.HarvestZone,
    }, Json);

    public const string Page = """
<!doctype html>
<html lang="fr">
<head>
<meta charset="utf-8">
<title>A2B · Carte des ressources</title>
<style>
:root{--bg:#12161c;--card:#1b212a;--text:#e8ecf2;--muted:#8b97a8;--line:#2a323d;--accent:#5b8cff;--route:#ffb84d;--tour:#3ec97c}
*{box-sizing:border-box}
body{margin:0;font:13px system-ui,Segoe UI,sans-serif;background:var(--bg);color:var(--text);display:flex;height:100vh;overflow:hidden}
#side{width:320px;flex:none;background:var(--card);border-right:1px solid var(--line);display:flex;flex-direction:column;overflow:hidden}
#side h1{font-size:15px;margin:12px 14px 4px}
.sec{padding:8px 14px;border-bottom:1px solid var(--line)}
.chip{display:inline-flex;align-items:center;gap:4px;margin:3px 4px 0 0;padding:2px 4px 2px 8px;border-radius:12px;background:#2a3a2e;border:1px solid #3a7d44}
.chip button{padding:0 5px;border:none;background:none}
#chips:empty::before{content:'Aucune : toutes les ressources des métiers cochés';color:var(--muted)}
.sec label{display:inline-flex;align-items:center;gap:4px;margin:2px 8px 2px 0}
select,button{font:inherit;color:var(--text);background:#232b36;border:1px solid var(--line);border-radius:6px;padding:4px 8px}
button{cursor:pointer}button:hover{border-color:var(--accent)}
button.main{background:var(--accent);border-color:var(--accent);color:#fff}
.muted{color:var(--muted)}
#route{flex:1;overflow:auto;padding:6px 14px;margin:0;list-style:none}
#route li{display:flex;align-items:center;gap:6px;padding:3px 0;border-bottom:1px dashed var(--line)}
#route li b{width:22px;text-align:right;color:var(--route)}
#route li span{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
#route li button{padding:0 5px}
#wrap{flex:1;position:relative}
canvas{position:absolute;inset:0;width:100%;height:100%;cursor:crosshair}
#tip{position:absolute;pointer-events:none;background:rgba(15,19,25,.95);border:1px solid var(--line);border-radius:6px;padding:6px 8px;max-width:320px;display:none;white-space:pre-line}
#legend{position:absolute;right:10px;bottom:10px;background:rgba(15,19,25,.85);border:1px solid var(--line);border-radius:6px;padding:6px 10px}
.dot{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:4px;vertical-align:-1px}
#msg{min-height:18px}
</style>
</head>
<body>
<div id="side">
  <h1>Carte des ressources</h1>
  <div class="sec">Personnage : <select id="bot"></select><div class="muted" id="botInfo"></div></div>
  <div class="sec" id="jobs"></div>
  <div class="sec">
    <b>Ressources à farmer</b><br>
    <select id="item" style="max-width:100%"><option value="0">+ Ajouter une ressource…</option></select>
    <div id="chips"></div>
    <div style="margin-top:6px;display:flex;flex-wrap:wrap;gap:4px">
      <button class="main" id="farm" title="Le bot farme ces ressources : il choisit la zone et calcule sa tournée tout seul">Farmer ces ressources (trajet auto)</button>
    </div>
    <label><input type="checkbox" id="atLevel" checked> seulement à mon niveau de métier</label><br>
    Monde : <select id="world"></select><br>
    <label><input type="checkbox" id="real" checked> vraie carte du jeu en fond</label>
  </div>
  <div class="sec">
    <b>Trajet</b> <span class="muted">— clique une map pour l'ajouter ou la retirer</span><br>
    <span id="routeInfo" class="muted"></span>
    <div style="margin-top:6px;display:flex;flex-wrap:wrap;gap:4px">
      <button id="optimize" title="Remet les maps dans l'ordre qui marche le moins (à vol d'oiseau)">Optimiser l'ordre</button>
      <button id="fromTour" title="Copie la tournée que le bot a calculée">Reprendre la tournée du bot</button>
      <button id="clear">Effacer</button>
      <button id="center" title="Recentre la carte sur le personnage (touche C)">Centrer sur le perso</button>
    </div>
    <div style="margin-top:6px;display:flex;flex-wrap:wrap;gap:4px">
      <button class="main" id="save">Envoyer au bot</button>
      <button id="auto" title="Le bot calcule sa propre tournée">Tournée automatique</button>
    </div>
    <div id="msg" class="muted"></div>
  </div>
  <ol id="route"></ol>
</div>
<div id="wrap"><canvas id="c"></canvas><div id="tip"></div>
  <div id="legend"><span class="dot" style="background:#3a7d44"></span>ressources (plus clair = plus nombreuses)<br>
  <span class="dot" style="background:var(--route)"></span>ton trajet &nbsp; <span class="dot" style="background:var(--tour)"></span>tournée du bot<br>
  <span class="dot" style="background:#ff4d6d;border-radius:5px"></span>personnage &nbsp; molette : zoom, glisser : déplacer</div>
</div>
<script>
const $ = id => document.getElementById(id);
let W = null, bot = null, route = [], view = {x: 0, y: 0, s: 18}, hover = null, mapsAt = new Map(), byId = new Map();
const q = () => bot ? `?bot=${encodeURIComponent(bot.id)}` : '';
async function get(u) { const r = await fetch(u); return r.json(); }

// The resources chosen one by one; none: every resource of the ticked jobs.
let chosen = [];
function wantedItems() {
  const jobs = [...document.querySelectorAll('#jobs input:checked')].map(i => +i.value);
  const atLevel = $('atLevel').checked, levels = bot?.jobLevels || {};
  const set = new Set();
  for (const r of W.resources) {
    if (chosen.length ? chosen.includes(r.item) : jobs.includes(r.job)) {
      if (!atLevel || r.level <= (levels[r.job] || 1)) set.add(r.item);
    }
  }
  return set;
}
function renderChips() {
  const box = $('chips'); box.innerHTML = '';
  for (const id of chosen) {
    const r = W.resources.find(r => r.item === id), c = document.createElement('span'), x = document.createElement('button');
    c.className = 'chip'; c.textContent = r ? `${r.name} (${W.jobs[r.job]} ${r.level})` : `ressource ${id}`;
    const lv = bot?.jobLevels?.[r?.job];
    if (r && lv !== undefined && r.level > lv) { c.title = `Ton niveau de ${W.jobs[r.job]} (${lv}) est trop bas : le bot ne la récoltera pas`; c.style.borderColor = '#d9822b'; }
    x.textContent = '✕'; x.title = 'Retirer'; x.onclick = () => { chosen = chosen.filter(i => i !== id); renderChips(); changed(); };
    c.append(x); box.append(c);
  }
}
async function farmChosen() {
  if (!bot) { $('msg').textContent = 'Aucun personnage connecté.'; return; }
  const body = { mode: 'harvest', harvestItems: chosen, harvestRoute: [] };
  await fetch('/api/settings' + q(), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  route = []; changed();
  $('msg').textContent = chosen.length ? `Le bot farme ${chosen.length} ressource(s) : il choisit la zone et sa tournée tout seul (mode Récolte).` : 'Le bot farme toutes les ressources des métiers cochés.';
  await refreshBot();
}
function worth(m, wanted) { let n = 0; for (const [i, c] of Object.entries(m[6])) if (wanted.has(+i)) n += c; return n; }

function buildIndex() {
  mapsAt.clear(); byId.clear();
  for (const m of W.maps) {
    byId.set(m[0], m);
    const k = `${m[1]},${m[2]},${m[3]}`;
    (mapsAt.get(k) || mapsAt.set(k, []).get(k)).push(m);
  }
}
function place(id) { const m = byId.get(id); if (m) return [m[1], m[2], m[3]]; const p = W.extra?.[id]; return p || null; }

function draw() {
  const c = $('c'), ctx = c.getContext('2d'), dpr = devicePixelRatio || 1;
  c.width = c.clientWidth * dpr; c.height = c.clientHeight * dpr; ctx.scale(dpr, dpr);
  const w = c.clientWidth, h = c.clientHeight, s = view.s, world = +$('world').value, t = ratio() * s;
  const X = x => (x - view.x) * s + w / 2, Y = y => (y - view.y) * t + h / 2;
  ctx.fillStyle = '#12161c'; ctx.fillRect(0, 0, w, h);
  const pic = $('real').checked && W.tiles && W.worlds?.[world];
  if (pic) drawTiles(ctx, pic, world, X, Y, w, h);
  else { ctx.fillStyle = '#1f2630'; for (const g of W.grid) if (g[2] === world) ctx.fillRect(X(g[0]) - s / 2, Y(g[1]) - t / 2, s - 1, t - 1); }
  ctx.globalAlpha = pic ? 0.72 : 1;
  const wanted = wantedItems();
  let most = 1; const cells = [];
  for (const [k, list] of mapsAt) {
    const [x, y, wd] = k.split(',').map(Number); if (wd !== world) continue;
    const n = list.reduce((a, m) => a + worth(m, wanted), 0);
    if (n > 0) { cells.push([x, y, n]); most = Math.max(most, n); }
  }
  for (const [x, y, n] of cells) {
    const k = Math.sqrt(n / most);
    ctx.fillStyle = `hsl(${130 - 70 * k},${45 + 40 * k}%,${22 + 38 * k}%)`;
    ctx.fillRect(X(x) - s / 2, Y(y) - t / 2, s - 1, t - 1);
    if (pic) { ctx.strokeStyle = 'rgba(0,0,0,.6)'; ctx.lineWidth = 1; ctx.strokeRect(X(x) - s / 2, Y(y) - t / 2, s - 1, t - 1); }
    if (s >= 22) { ctx.fillStyle = '#0b0e12'; ctx.font = `${Math.min(12, s / 2.2)}px system-ui`; ctx.textAlign = 'center'; ctx.textBaseline = 'middle'; ctx.fillText(Math.round(n), X(x), Y(y)); }
  }
  ctx.globalAlpha = 1;
  const path = (ids, color, dash, numbers) => {
    const pts = ids.map(place).filter(p => p && p[2] === world);
    if (!pts.length) return;
    ctx.strokeStyle = color; ctx.lineWidth = 2; ctx.setLineDash(dash); ctx.beginPath();
    pts.forEach((p, i) => i ? ctx.lineTo(X(p[0]), Y(p[1])) : ctx.moveTo(X(p[0]), Y(p[1])));
    if (pts.length > 2) ctx.closePath();
    ctx.stroke(); ctx.setLineDash([]);
    pts.forEach((p, i) => {
      ctx.strokeStyle = color; ctx.lineWidth = 2; ctx.strokeRect(X(p[0]) - s / 2 + 1, Y(p[1]) - t / 2 + 1, s - 3, t - 3);
      if (numbers && s >= 12) { ctx.fillStyle = color; ctx.font = `bold ${Math.min(13, s / 1.8)}px system-ui`; ctx.textAlign = 'left'; ctx.textBaseline = 'top'; ctx.fillText(i + 1, X(p[0]) - s / 2 + 2, Y(p[1]) - s / 2 + 1); }
    });
  };
  if (bot?.tour?.length) path(bot.tour, '#3ec97c', [5, 4], false);
  path(route, '#ffb84d', [], true);
  const tp = bot?.target && place(bot.target);
  if (tp && tp[2] === world) { ctx.strokeStyle = '#fff'; ctx.lineWidth = 2; ctx.strokeRect(X(tp[0]) - s / 2 - 2, Y(tp[1]) - t / 2 - 2, s + 3, t + 3); }
  const me = bot?.map && place(bot.map);
  if (me && me[2] === world) { ctx.fillStyle = '#ff4d6d'; ctx.beginPath(); ctx.arc(X(me[0]), Y(me[1]), Math.max(4, s / 3.2), 0, 7); ctx.fill(); }
  if (hover) { ctx.strokeStyle = '#fff'; ctx.lineWidth = 1; ctx.strokeRect(X(hover[0]) - s / 2, Y(hover[1]) - t / 2, s - 1, t - 1); }
}

// The client's world map picture, in 1024 px tiles row by row, at the zoom nearest the screen's.
const tiles = new Map();
function drawTiles(ctx, p, world, X, Y, w, h) {
  const zooms = Object.keys(p.zooms).map(Number).sort((a, b) => a - b);
  const want = view.s / p.w, z = zooms.find(z => z >= want) || zooms[zooms.length - 1];
  const cols = Math.ceil(p.width * z / 1024), count = p.zooms[String(z)] ?? p.zooms[z];
  const mx = px => (px - p.x) / p.w - 0.5, my = py => (py - p.y) / p.h - 0.5;
  for (let i = 1; i <= count; i++) {
    const col = (i - 1) % cols, row = Math.floor((i - 1) / cols);
    const left = X(mx(col * 1024 / z)), top = Y(my(row * 1024 / z)), size = 1024 / z / p.w * view.s, sizeY = 1024 / z / p.w * view.s;
    if (left > w || top > h || left + size < 0 || top + sizeY < 0) continue;
    const key = `${world}/${z}/${i}`;
    let img = tiles.get(key);
    if (!img) { img = new Image(); img.onload = () => draw(); img.src = `/harvest/tile/${key}.jpg`; tiles.set(key, img); }
    if (img.complete && img.naturalWidth) ctx.drawImage(img, left, top, img.naturalWidth / z / p.w * view.s, img.naturalHeight / z / p.w * view.s);
  }
}

// A map is wider than high on the game's picture: the cells keep its shape when the picture is shown.
function ratio() { const p = $('real').checked && W.tiles && W.worlds?.[$('world').value]; return p ? p.h / p.w : 1; }

function cellAt(ev) {
  const c = $('c'), r = c.getBoundingClientRect(), s = view.s;
  return [Math.round((ev.clientX - r.left - c.clientWidth / 2) / s + view.x), Math.round((ev.clientY - r.top - c.clientHeight / 2) / (s * ratio()) + view.y)];
}
function richest(x, y) {
  const list = mapsAt.get(`${x},${y},${$('world').value}`) || [], wanted = wantedItems();
  return list.slice().sort((a, b) => worth(b, wanted) - worth(a, wanted) || b[5] - a[5])[0] || null;
}
function resName(i) { return W.resources.find(r => r.item === +i)?.name || `ressource ${i}`; }

function showTip(ev, cell) {
  const tip = $('tip'), list = mapsAt.get(`${cell[0]},${cell[1]},${$('world').value}`) || [];
  if (!list.length) { tip.style.display = 'none'; return; }
  const wanted = wantedItems();
  tip.textContent = `[${cell[0]},${cell[1]}]\n` + list.map(m => {
    const sub = W.subs[m[4]];
    const items = Object.entries(m[6]).sort((a, b) => b[1] - a[1]).map(([i, c]) => `${wanted.has(+i) ? '• ' : '  '}${resName(i)} ×${c}`).join('\n');
    return `map ${m[0]}${sub ? ' — ' + sub.name + ' (niv. ' + sub.level + ')' : ''}${m[5] ? '' : ' (intérieur)'}\n${items}`;
  }).join('\n\n');
  const r = $('wrap').getBoundingClientRect();
  tip.style.left = Math.min(ev.clientX - r.left + 14, r.width - 330) + 'px'; tip.style.top = (ev.clientY - r.top + 14) + 'px'; tip.style.display = 'block';
}

function renderRoute() {
  const wanted = wantedItems();
  $('route').innerHTML = '';
  route.forEach((id, i) => {
    const m = byId.get(id), li = document.createElement('li');
    const n = m ? Math.round(worth(m, wanted)) : 0;
    li.innerHTML = `<b>${i + 1}</b><span>${m ? `[${m[1]},${m[2]}] ` : ''}${m && W.subs[m[4]] ? W.subs[m[4]].name : 'map ' + id} — ${n} ress.</span>`;
    const up = document.createElement('button'); up.textContent = '↑'; up.onclick = () => { if (i) { [route[i - 1], route[i]] = [route[i], route[i - 1]]; changed(); } };
    const del = document.createElement('button'); del.textContent = '✕'; del.onclick = () => { route.splice(i, 1); changed(); };
    li.append(up, del); $('route').append(li);
  });
  let total = 0;
  for (let i = 0; i < route.length; i++) total += dist(route[i], route[(i + 1) % route.length]);
  $('routeInfo').textContent = route.length ? `${route.length} map(s), environ ${total} map(s) de marche par tour` : 'aucun trajet : le bot calcule sa tournée';
}
function changed() { renderRoute(); draw(); }
function dist(a, b) { const p = place(a), r = place(b); return p && r ? Math.abs(p[0] - r[0]) + Math.abs(p[1] - r[1]) + (p[2] === r[2] ? 0 : 50) : 50; }

function optimize() {
  if (route.length < 3) return;
  const start = bot?.map && place(bot.map) ? bot.map : route[0];
  const left = new Set(route), order = []; let at = start;
  while (left.size) { let best = null; for (const m of left) if (best === null || dist(at, m) < dist(at, best)) best = m; order.push(best); left.delete(best); at = best; }
  const cost = o => o.reduce((a, m, i) => a + dist(m, o[(i + 1) % o.length]), 0);
  for (let pass = 0, better = true; better && pass < 20; pass++) {
    better = false;
    for (let i = 0; i < order.length - 1; i++) for (let j = i + 1; j < order.length; j++) {
      const before = cost(order); const seg = order.slice(i, j + 1).reverse(); const o = order.slice(); o.splice(i, seg.length, ...seg);
      if (cost(o) < before) { order.splice(0, order.length, ...o); better = true; }
    }
  }
  route = order; changed(); $('msg').textContent = 'Ordre optimisé (pense à l\'envoyer au bot).';
}

async function save(list) {
  if (!bot) { $('msg').textContent = 'Aucun personnage connecté.'; return; }
  await fetch('/api/settings' + q(), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ harvestRoute: list }) });
  $('msg').textContent = list.length ? `Trajet de ${list.length} map(s) envoyé : le bot le suit en mode Récolte.` : 'Tournée automatique : le bot calcule la sienne.';
  await refreshBot();
}

async function refreshBot() {
  const id = $('bot').value;
  bot = id ? await get('/api/harvest/bot?bot=' + encodeURIComponent(id)) : null;
  $('botInfo').textContent = bot ? `${bot.mode === 'harvest' ? 'en mode Récolte' : 'mode ' + bot.mode}${bot.zone ? ' · zone ' + bot.zone : ''}${bot.tour?.length ? ' · tournée de ' + bot.tour.length + ' maps' : ''}` : 'aucun personnage connecté';
  draw();
}

function jobsUi() {
  const box = $('jobs'); box.innerHTML = 'Métiers : ';
  for (const [id, name] of Object.entries(W.jobs)) {
    const l = document.createElement('label'), i = document.createElement('input');
    i.type = 'checkbox'; i.value = id; i.checked = bot ? bot.jobs.includes(+id) : ['28', '36'].includes(id);
    i.onchange = changed; l.append(i, ' ' + name + (bot?.jobLevels?.[id] ? ` (${bot.jobLevels[id]})` : '')); box.append(l);
  }
}

async function start() {
  W = await get('/api/harvest/world');
  buildIndex();
  const bots = await get('/api/bots').catch(() => []);
  for (const b of bots || []) { const o = document.createElement('option'); o.value = b.id; o.textContent = b.name; $('bot').append(o); }
  const want = new URLSearchParams(location.search).get('bot'); if (want) $('bot').value = want;
  await refreshBot();
  jobsUi();
  for (const r of W.resources) { const o = document.createElement('option'); o.value = r.item; o.textContent = `${W.jobs[r.job]} ${r.level} — ${r.name}`; $('item').append(o); }
  chosen = (bot?.items || []).slice(); renderChips();
  $('item').onchange = () => { const v = +$('item').value; if (v && !chosen.includes(v)) { chosen.push(v); renderChips(); changed(); } $('item').value = 0; };
  $('farm').onclick = farmChosen;
  const worlds = {}; for (const m of W.maps) worlds[m[3]] = (worlds[m[3]] || 0) + 1;
  for (const [w, n] of Object.entries(worlds).sort((a, b) => b[1] - a[1])) { const o = document.createElement('option'); o.value = w; o.textContent = `monde ${w} (${n} maps)`; $('world').append(o); }
  route = bot?.route?.slice() || [];
  const me = bot?.map && place(bot.map);
  if (me) { $('world').value = me[2]; view.x = me[0]; view.y = me[1]; }
  else { const m = W.maps.filter(m => m[3] === +$('world').value); view.x = m.reduce((a, m) => a + m[1], 0) / m.length; view.y = m.reduce((a, m) => a + m[2], 0) / m.length; }
  $('atLevel').onchange = changed; $('world').onchange = draw; $('real').onchange = draw;
  $('bot').onchange = async () => { await refreshBot(); jobsUi(); route = bot?.route?.slice() || []; chosen = (bot?.items || []).slice(); renderChips(); changed(); };
  $('optimize').onclick = optimize;
  $('fromTour').onclick = () => { route = (bot?.tour || []).slice(); changed(); };
  $('clear').onclick = () => { route = []; changed(); };
  const centerOnBot = () => { const p = bot?.map && place(bot.map); if (p) { $('world').value = p[2]; view.x = p[0]; view.y = p[1]; draw(); } else $('msg').textContent = 'Position du personnage inconnue.'; };
  $('center').onclick = centerOnBot;
  window.onkeydown = e => {
    if (e.target.tagName === 'INPUT' || e.target.tagName === 'SELECT') return;
    const step = 40 / view.s;
    if (e.key === 'c' || e.key === 'C') centerOnBot();
    else if (e.key === 'ArrowLeft') view.x -= step; else if (e.key === 'ArrowRight') view.x += step;
    else if (e.key === 'ArrowUp') view.y -= step; else if (e.key === 'ArrowDown') view.y += step;
    else if (e.key === '+' || e.key === '=') view.s = Math.min(60, view.s * 1.2); else if (e.key === '-') view.s = Math.max(4, view.s / 1.2);
    else return;
    e.preventDefault(); draw();
  };
  $('save').onclick = () => save(route);
  $('auto').onclick = () => { route = []; changed(); save([]); };
  const c = $('c'); let drag = null, moved = false;
  c.onmousedown = e => { drag = [e.clientX, e.clientY, view.x, view.y]; moved = false; };
  window.onmouseup = e => {
    if (drag && !moved && e.target === c) {
      const m = richest(...cellAt(e));
      if (m) { const i = route.indexOf(m[0]); if (i >= 0) route.splice(i, 1); else route.push(m[0]); changed(); }
    }
    drag = null;
  };
  c.onmousemove = e => {
    if (drag) { const dx = e.clientX - drag[0], dy = e.clientY - drag[1]; if (Math.abs(dx) + Math.abs(dy) > 4) moved = true; view.x = drag[2] - dx / view.s; view.y = drag[3] - dy / (view.s * ratio()); draw(); return; }
    const cell = cellAt(e); if (!hover || hover[0] !== cell[0] || hover[1] !== cell[1]) { hover = cell; draw(); } showTip(e, cell);
  };
  c.onmouseleave = () => { hover = null; $('tip').style.display = 'none'; draw(); };
  // The zoom keeps the point under the mouse where it is.
  c.onwheel = e => {
    e.preventDefault();
    const r = c.getBoundingClientRect(), ox = e.clientX - r.left - c.clientWidth / 2, oy = e.clientY - r.top - c.clientHeight / 2;
    const before = [view.x + ox / view.s, view.y + oy / (view.s * ratio())];
    view.s = Math.min(60, Math.max(4, view.s * (e.deltaY < 0 ? 1.15 : 1 / 1.15)));
    view.x = before[0] - ox / view.s; view.y = before[1] - oy / (view.s * ratio());
    draw();
  };
  // A double click centres the map there.
  c.ondblclick = e => { const [x, y] = cellAt(e); view.x = x; view.y = y; draw(); };
  window.onresize = draw;
  changed();
  setInterval(refreshBot, 5000);
}
start();
</script>
</body>
</html>
""";
}
