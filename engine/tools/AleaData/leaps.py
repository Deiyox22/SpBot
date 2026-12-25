# Writes data/[<server>/]alea-leaps.json: the spells that take their caster to a free cell (FightBot.Leaps.cs), from the game's tables.
#   python engine/tools/AleaData/leaps.py <folder of d2o.py>                       Alea
#   python engine/tools/AleaData/leaps.py <folder of d2o.py> <folder of zia.py>    the Zia server of A2B_PROFILE (as extract.py)
# Format: { "<spell>": { "<grade>": { ap, min, max, los, line, diag, boost, turn, rest, hurts, not: [states that forbid it] } } }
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

TELEPORT = 4
HURTS = set(range(85, 101)) | {141, 2822, 2828}   # damage, steals, kills
out = {}
for sid, s in spells.items():
    for grade, lid in enumerate(s.get('spellLevels') or [], 1):
        lv = levels.get(lid)
        if not lv or lv.get('needTakenCell'):
            continue
        # Only the caster itself, at once, and to the cell aimed at.
        jump = next((e for e in lv['effects'] if e['effectId'] == TELEPORT and (e.get('triggers') or 'I') == 'I' and not e.get('delay')), None)
        if not jump:
            continue
        words = (jump.get('targetMask') or '').split(',') + (lv.get('statesCriterion') or '').split('&')
        # "*e7": the caster must not be under state 7; "*E7": it must be, so not to be counted on. "HS!7" / "HS=7" say the same.
        if any(w.startswith('*E') or w.startswith('HS=') for w in words) or '|' in (lv.get('statesCriterion') or ''):
            continue
        never = sorted({int(w[2:]) for w in words if w.startswith('*e') and w[2:].isdigit()} | {int(w[3:]) for w in words if w.startswith('HS!') and w[3:].isdigit()})
        out.setdefault(str(sid), {})[str(grade)] = {
            'ap': lv['apCost'], 'min': max(1, lv['minRange']), 'max': lv['range'], 'los': lv['castTestLos'], 'line': lv['castInLine'], 'diag': lv['castInDiagonal'],
            'boost': lv['rangeCanBeBoosted'], 'turn': lv['maxCastPerTurn'], 'rest': max(lv['minCastInterval'], lv.get('globalCooldown') or 0),
            'hurts': any(e['effectId'] in HURTS for e in lv['effects']), 'not': never}
path = os.path.join(out_dir, 'alea-leaps.json')
with open(path, 'w', encoding='utf-8') as f:
    json.dump(out, f, separators=(',', ':'))
print(len(out), 'spells that teleport,', os.path.getsize(path), 'bytes ->', os.path.normpath(path))
