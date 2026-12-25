# Writes data/alea-dungeon-care.json: for each dungeon of the Tables, how the bot deals with what protects its boss.
#   none       nothing protects the boss
#   handled    a rule makes it vulnerable (data/monster-rules.json, boss-rules-auto.json, boss-protections.md)
#   wait       the protection falls by itself, or the bot waits for it to fall
#   unhandled  protected, and no rule: the bot hits it and learns
# The Table plays them in that order. Run ladder.py first.   python engine/tools/AleaData/dungeon_care.py
import collections, json, os, re, sys
here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, here)
from d2o import D2O

data = os.path.join(here, '..', '..', 'data')
common = os.path.join(os.environ['LOCALAPPDATA'], 'Alea', 'client-patched', 'data', 'common')
load = lambda f: json.load(open(os.path.join(data, f), encoding='utf-8'))
achievements, objectives = D2O(os.path.join(common, 'Achievements.d2o')).all(), D2O(os.path.join(common, 'AchievementObjectives.d2o')).all()
mechanics = load('boss-mechanics.json')['bosses']
report = {int(i): k.strip() for i, k in re.findall(r'^\| (\d+) \|[^|]*\|([^|]*)\|', open(os.path.join(data, 'boss-protections.md'), encoding='utf-8').read(), re.M)}
rules = {i: r for f in ('boss-rules-auto.json', 'monster-rules.json') for r in load(f)['rules'] for i in r.get('ids', [])}
RANK = ['none', 'handled', 'wait', 'unhandled']


def care(boss):
    rule, m = rules.get(boss, {}), mechanics.get(str(boss))
    resist = list(m['resistances'].values()) if m else []
    if rule.get('manual'):
        return 'unhandled'
    if sum(r >= 100 for r in resist) >= 4:
        # Resistances to bring down: a rule that only waits for it does nothing for it.
        return 'handled' if rule.get('actions') else 'wait' if rule or min(resist) < 100 else 'unhandled'
    if rule.get('actions') or rule.get('killFirst') or rule.get('vulnerableWhen'):
        return 'handled'
    if boss not in report:
        return 'none' if m else 'wait'
    kind = report[boss]
    return 'wait' if kind.startswith('attend') else 'unhandled' if 'apprend' in kind or 'joueur' in kind else 'handled'


bosses = collections.defaultdict(set)
for a, dungeon in load('alea-ladder.json')['achievements'].items():
    for o in achievements[int(a)]['objectiveIds']:
        bosses[dungeon] |= {int(m) for m in re.findall(r'EM>(\d+)', (objectives.get(o) or {}).get('criterion') or '')}
out = {d: max((care(b) for b in found), key=RANK.index) for d, found in sorted(bosses.items())}
with open(os.path.join(data, 'alea-dungeon-care.json'), 'w', encoding='utf-8') as f:
    json.dump({'source': 'tools/AleaData/dungeon_care.py: how the bot deals with what protects the boss of each dungeon', 'care': out}, f, separators=(',', ':'))
names = load('alea-names.json')['dungeons']
for kind in RANK:
    print(kind, [names.get(str(d), {}).get('name', d) for d, k in out.items() if k == kind])
