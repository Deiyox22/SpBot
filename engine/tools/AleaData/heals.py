# Writes data/[<server>/]alea-heals.json: the spells that give life back at once to the caster or its team (FightBot.Heal.cs), from the game's tables.
#   python engine/tools/AleaData/heals.py <folder of d2o.py>                       Alea
#   python engine/tools/AleaData/heals.py <folder of d2o.py> <folder of zia.py>    the Zia server of A2B_PROFILE (as extract.py)
# Format: { "<spell>": { "<grade>": { ap, min, max, los, line, diag, boost, free, turn, target, rest, states, self, team, area, flat, el, part } } }
#   self / team: whom it heals; flat: life before the caster's characteristic of element el; part: % of the target's life.
import json, os, sys
DATA = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'data')
if len(sys.argv) > 2:
    sys.path.insert(0, os.path.abspath(sys.argv[2]))
    import zia
    spells, levels = zia.D2O('Spells.d2o').all(), zia.D2O('SpellLevels.d2o').all()
    out_dir = os.path.join(DATA, 'zia' if zia.PROFILE == 'retrozia' else zia.PROFILE)
else:
    sys.path.insert(0, os.path.abspath(sys.argv[1]))
    from d2o import D2O
    base = os.path.join(os.environ['LOCALAPPDATA'], 'Alea', 'client-patched', 'data', 'common')
    spells, levels, out_dir = D2O(os.path.join(base, 'Spells.d2o')).all(), D2O(os.path.join(base, 'SpellLevels.d2o')).all(), DATA

FLAT = {81, 108, 143, 2998, 2999, 3000, 3002}
PART = {1109}
HURTS = set(range(85, 101)) | {141, 2822, 2828}   # damage, steals, kills
out = {}
for sid, s in spells.items():
    for grade, lid in enumerate(s.get('spellLevels') or [], 1):
        lv = levels.get(lid)
        if not lv:
            continue
        row = {'self': False, 'team': False, 'area': '', 'flat': 0, 'el': 2, 'part': 0}
        bad = False
        for e in lv['effects']:
            words = (e.get('targetMask') or '').split(',')
            # "a" the whole team with the caster, "g" the team without it, "C" the caster (Mot Turbulent, mask a, cast on oneself: +4878, 22 Dec).
            mine, team = 'a' in words or 'C' in words, 'a' in words or 'g' in words
            if not mine and not team:
                continue
            if e['effectId'] in HURTS:
                bad = True
            if e['effectId'] not in FLAT | PART or (e.get('triggers') or 'I') != 'I' or e.get('delay') or e.get('duration'):
                continue
            # Only under a state, a share of life or for some kinds of fighters: not to be counted on.
            if any(w.lstrip('*')[:1] in ('E', 'v', 'V') or w[:1] == 'P' for w in words) or (any(w[:1] == 'F' for w in words) and e['effectId'] in FLAT):
                continue
            row['self'] |= mine
            row['team'] |= team
            row['area'] = e.get('rawZone') or 'P1'
            if e['effectId'] in PART:
                row['part'] = max(row['part'], e['diceNum'])
            else:
                average = (e['diceNum'] + max(e['diceNum'], e['diceSide'])) / 2
                if average > row['flat']:
                    row['flat'] = average
                    el = e.get('effectElement')
                    row['el'] = el if el in (0, 1, 2, 3, 4) else 2
        if bad or not (row['self'] or row['team']) or not (row['flat'] or row['part']):
            continue
        row.update({'ap': lv['apCost'], 'min': lv['minRange'], 'max': lv['range'], 'los': lv['castTestLos'], 'line': lv['castInLine'], 'diag': lv['castInDiagonal'],
                    'boost': lv['rangeCanBeBoosted'], 'free': lv['needFreeCell'], 'turn': lv['maxCastPerTurn'], 'target': lv['maxCastPerTarget'],
                    'rest': max(lv['minCastInterval'], lv.get('globalCooldown') or 0), 'states': lv.get('statesCriterion') or ''})
        out.setdefault(str(sid), {})[str(grade)] = row
path = os.path.join(out_dir, 'alea-heals.json')
with open(path, 'w', encoding='utf-8') as f:
    json.dump(out, f, separators=(',', ':'))
print(len(out), 'spells that heal,', os.path.getsize(path), 'bytes ->', os.path.normpath(path))
