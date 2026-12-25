"""Writes data/auralis/: what the bot needs to know of Auralis (Dofus 3), from the client's tables already extracted in A2B/serveur-dofus3/donnees (only read).
1. dotnet run --project tools/AuralisData --artifacts-path <temp> -- <data-18.pack> <tables>
2. python tools/AuralisData/make.py <tables> <A2B/tools/GearData> <data/auralis> <donnees/tables/mapscrollactions.json>
The tools of GearData run as they are on these tables: this file stands in for d2o.py and i18n.py."""
import collections, contextlib, heapq, io, json, os, shutil, sys, types

tables, tools, out = map(os.path.abspath, sys.argv[1:4])
work = os.path.join(tables, 'work')
new = os.path.join(work, 'data')
os.makedirs(new, exist_ok=True)
os.environ.setdefault('LOCALAPPDATA', work)


def load(name):
    return json.load(open(os.path.join(tables, name + '.json'), encoding='utf-8'))


def write(name, what):
    json.dump(what, open(os.path.join(new, name), 'w', encoding='utf-8'), ensure_ascii=False, separators=(',', ':'))
    print('%-26s %d' % (name, len(what)))


texts = {int(k): v for k, v in load('texts').items()}
cache = {}


def table(name):
    if name not in cache:
        cache[name] = {int(k): v for k, v in load(name).items()}
    return cache[name]


class D2O:
    def __init__(self, path): self.idx = table(os.path.splitext(os.path.basename(path))[0])
    def all(self): return dict(self.idx)
    def get(self, key): return self.idx[key]


class I:
    def __init__(self, path=None): pass
    def __call__(self, key): return texts.get(key, '?')


for module, cls in (('d2o', D2O), ('i18n', I)):
    sys.modules[module] = types.ModuleType(module)
    setattr(sys.modules[module], cls.__name__, cls)
for tool in ('spells', 'states', 'self_spells', 'utility_spells'):
    said = io.StringIO()
    with contextlib.redirect_stdout(said):
        exec(compile(open(os.path.join(tools, tool + '.py'), encoding='utf-8').read(), tool + '.py', 'exec'), {'__name__': '__main__', '__file__': os.path.join(work, 'tools', 'GearData', tool + '.py')})
    print(tool, (said.getvalue().strip().splitlines() or ['ok'])[-1][:90].replace(work, ''))

write('alea-spell-names.json', {k: texts[s['nameId']] for k, s in ((str(k), s) for k, s in table('Spells').items()) if texts.get(s['nameId'], '?') not in ('', '?')})
monsters = table('Monsters')
write('alea-bosses.json', {'source': 'names of the bosses (Monsters table)', 'names': sorted({m['name'] for m in monsters.values() if m['isBoss']})})
rows = json.load(open(sys.argv[4], encoding='utf-8'))['records']
write('alea-scroll.json', {k: s for k, s in ((k, {side: a[side + 'MapId'] for side in ('top', 'bottom', 'left', 'right') if a[side + 'Exists'] and a[side + 'MapId']}) for k, a in rows.items()) if s})
for name in ('alea-names', 'zia-maps', 'alea-zones', 'alea-monster-stats', 'monster-traits'):
    shutil.copyfile(os.path.join(tables, name + '.json'), os.path.join(new, name + '.json'))

# Dungeons: the door, the replies that let in, the maps of an exit, the keys. The keeper is known by name from the older game's guide
# (same people, same ids); where it is not, the bot asks whoever stands at the door.
gates = load('gates')
keepers = {}
older = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'data', 'zia')
named = json.load(open(os.path.join(older, 'alea-names.json'), encoding='utf-8'))['dungeons']
for d, g in json.load(open(os.path.join(older, 'npc-dungeon-guide.json'), encoding='utf-8')).items():
    keepers[named[d]['name']] = g['npc']
grids = load('zia-maps')

# On foot from a zaap, by the edges alone (what the bot's own routes know); then, for a door further in, the doors and cells to take from there.
scroll = json.load(open(os.path.join(new, 'alea-scroll.json'), encoding='utf-8'))
foot, todo = set(), [str(z) for z in load('waypoints')]
while todo:
    k = todo.pop()
    if k in foot or k not in grids:
        continue
    foot.add(k)
    todo += [str(scroll.get(k, {}).get(side) or v) for v, side in zip(grids[k][1:5], ('top', 'bottom', 'left', 'right')) if scroll.get(k, {}).get(side) or v]
into = collections.defaultdict(list)
for w in load('ways'):
    into[(w[2], w[3])].append(w)


def way(door):
    """The last maps before a door, from the first one the bot walks to by itself; None when the client knows no way."""
    best, heap, n = {}, [], 0
    for v in into:
        if v[0] == door:
            best[v] = (0, None)
            heap.append((0, n, v)); n += 1
    heapq.heapify(heap)
    while heap:
        cost, _, v = heapq.heappop(heap)
        if cost > best[v][0]:
            continue
        if str(v[0]) in foot:
            steps = []
            while best[v][1]:
                w = best[v][1]
                steps.append({'from': w[0], 'cell': w[5] if w[4] != 1 and w[4] != 2 else -1, 'to': w[7] if w[4] in (1, 2) else 0, 'arrived': w[2], 'element': w[8] if w[4] == 32 else 0})
                v = (w[2], w[3])
            return steps
        for w in into[v]:
            u, c = (w[0], w[1]), cost + 1 + 50 * w[9]
            if u[0] != v[0] and (u not in best or c < best[u][0]):
                best[u] = (c, w)
                heapq.heappush(heap, (c, n, u)); n += 1
    return None


guide = {}
for d, g in gates['dungeons'].items():
    door = g['entrance'] or g['exit']
    if not door:
        continue
    near = [door] + [m for m in [g['exit']] + (grids.get(str(door)) or [0] * 5)[1:5] if m and m != door]
    guide[d] = {'npc': keepers.get(g['name'], 0), 'replies': gates['keyring'] + gates['key'], 'confirm': gates['confirm'], 'any': True, 'near': list(dict.fromkeys(near))}
    if str(door) not in foot and (steps := way(door)):
        guide[d]['route'] = steps
write('npc-dungeon-guide.json', guide)
print('doors on foot:', sum(str(g['near'][0]) in foot for g in guide.values()), 'through doors:', sum('route' in g for g in guide.values()))
print('keepers known by name:', sum(1 for g in guide.values() if g['npc']), 'of', len(guide))
write('dungeon-exits.json', {'maps': gates['exitMaps'], 'replies': gates['leave'], 'confirm': gates['confirm']})
goods = load('items')
write('alea-items.json', goods)
write('alea-keys.json', {str(k): goods['items'][str(k)][0] for g in gates['dungeons'].values() for k in g['keys'] if str(k) in goods['items']})
write('alea-travel.json', {'keys': {}, 'entrances': {d: g['entrance'] for d, g in gates['dungeons'].items() if g['entrance']}, 'positions': load('places'), 'zaaps': load('waypoints')})

# Harvest: the skills that gather, and what grows in each sub-area (the client says what, not how many nor where).
skills = load('skills')
skills = [s for s in skills if s['job'] != 1]
used = {s['job'] for s in skills}
zones = {str(z['sub']): z for z in load('alea-zones')}
write('alea-harvest.json', {'worlds': {}, 'jobs': {k: v for k, v in load('jobs').items() if int(k) in used}, 'skills': skills, 'looks': [], 'maps': {},
                            'subs': {k: {'name': zones[k]['name'], 'level': zones[k]['level'], 'items': {str(i): 1 for i in v}, 'maps': zones[k]['maps']} for k, v in load('gathered').items() if k in zones}})
os.makedirs(out, exist_ok=True)
for f in os.listdir(new):
    shutil.copyfile(os.path.join(new, f), os.path.join(out, f))
print('written to', out)
