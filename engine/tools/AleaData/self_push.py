# Writes data/alea-self-push.json: the spells that push from the centre of their area, their caster included (effect 5, mask with "a", at once):
# cast behind oneself, they throw the character against what stands before it (Vapor, for Obsidiantre).
#   python engine/tools/AleaData/self_push.py
import json, os, re, sys
here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, here)
from d2o import D2O
from i18n import I

root = os.path.join(os.environ['LOCALAPPDATA'], 'Alea', 'client-patched', 'data')
name = I(os.path.join(root, 'i18n', 'i18n_fr.d2i'))
spells, levels = (D2O(os.path.join(root, 'common', f)).all() for f in ('Spells.d2o', 'SpellLevels.d2o'))
out = {}
for i, s in sorted(spells.items()):
    grades = {}
    for l in (levels[x] for x in s['spellLevels'] if x in levels):
        for e in l['effects']:
            zone = re.fullmatch(r'([QXC])(\d+)(?:,(\d+))?', e.get('rawZone') or '')
            if e['effectId'] != 5 or 'a' not in (e.get('targetMask') or '').split(',') or (e.get('triggers') or 'I') != 'I' or e.get('delay') or not zone or int(zone[2]) < 1 or l['range'] > 63:
                continue
            grades[l['grade']] = {'push': e['diceNum'], 'from': max(1, int(zone[3] or 0)), 'to': int(zone[2]), 'enemies': 'A' in e['targetMask'].split(','), 'ap': l['apCost'], 'min': l['minRange'], 'max': l['range'],
                                  'boost': bool(l['rangeCanBeBoosted']), 'los': bool(l['castTestLos']), 'line': bool(l['castInLine']), 'diagonal': bool(l['castInDiagonal']),
                                  'freeCell': bool(l.get('needFreeCell')), 'perTurn': l['maxCastPerTurn']}
            break
    if grades:
        out[i] = grades
with open(os.path.join(here, '..', '..', 'data', 'alea-self-push.json'), 'w', encoding='utf-8') as f:
    json.dump({'source': 'Spells.d2o, SpellLevels.d2o (tools/AleaData/self_push.py): spells that push their own caster away from the centre of their area', 'spells': out}, f, separators=(',', ':'))
print(len(out), [(i, name(spells[i]['nameId'])) for i in out][:60])
own = {w: [int(m[1]) for m in re.finditer(r'^(\d+) ', open(os.path.join(here, '..', '..', 'data', f'spells-effects.{w}.txt'), encoding='utf-8').read(), re.M)] for w in ('DeixOne', 'Deixa') if os.path.exists(os.path.join(here, '..', '..', 'data', f'spells-effects.{w}.txt'))}
for w, ids in own.items():
    print(w, [(i, name(spells[i]['nameId']), list(out[i].values())[-1]) for i in ids if i in out])
