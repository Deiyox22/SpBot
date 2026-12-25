# Writes data/alea-ladder.json: the dungeon of every "beat this boss in its dungeon" achievement, for the first ranks of Alea's Ascension
# (their Table is an achievement made of such achievements: AscensionStatusMessage, entries objectiveId and achievementId).
#   python engine/tools/AleaData/ladder.py
import json, os, re, sys, unicodedata
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from d2o import D2O
from i18n import I

base = os.path.join(os.environ['LOCALAPPDATA'], 'Alea', 'client-patched', 'data')
names = I(os.path.join(base, 'i18n', 'i18n_fr.d2i'))
read = lambda f: D2O(os.path.join(base, 'common', f)).all()
plain = lambda t: ''.join(c for c in unicodedata.normalize('NFD', t or '') if unicodedata.category(c) != 'Mn').lower().replace('\u2019', "'").strip()
achievements, objectives, dungeons = read('Achievements.d2o'), read('AchievementObjectives.d2o'), read('Dungeons.d2o')
by_name = {}
for i, d in sorted(dungeons.items()):
    by_name.setdefault(plain(names(d['nameId'])), i)
# The dungeons the achievements name differently, matched by their boss.
BY_HAND = {31: 58, 20: 61, 486: 62, 892: 71, 3090: 134}
ladder, missing = {}, []
for i, a in achievements.items():
    goals = [objectives[o]['criterion'] for o in a['objectiveIds'] if o in objectives]
    if len(goals) >= 2 and all(re.fullmatch(r'\(?EM>\d+,0,d\)?|\(?PL>\d+\)?', g or '') for g in goals) and any('EM>' in g for g in goals) and any('PL>' in g for g in goals):
        name = names(a['nameId'])
        found = BY_HAND.get(i) or by_name.get(plain(name))
        if found:
            ladder[i] = found
        else:
            missing.append((i, a['level'], name))
steps = {}
for i, o in objectives.items():
    m = re.fullmatch(r'\(OA=(\d+)\)', o['criterion'] or '')
    if m and int(m[1]) in ladder:
        steps[i] = ladder[int(m[1])]
out = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'data', 'alea-ladder.json')
with open(out, 'w', encoding='utf-8') as f:
    json.dump({'source': 'Achievements.d2o, AchievementObjectives.d2o, Dungeons.d2o: achievement or objective -> dungeon', 'achievements': ladder, 'objectives': steps}, f, separators=(',', ':'))
print(len(ladder), 'achievements', len(steps), 'objectives; no dungeon of that name:', missing)
gates = [a for a in achievements.values() if len(a['objectiveIds']) > 4 and sum(o in steps for o in a['objectiveIds']) > 3]
for a in gates:
    print(a['id'], a['level'], names(a['nameId']), sum(o in steps for o in a['objectiveIds']), '/', len(a['objectiveIds']), [names(objectives[o]['nameId']) for o in a['objectiveIds'] if o not in steps])
