# Writes data/alea-ap-removal.json: the spells whose cast tries to take AP from an enemy (effects 84, 101, 168, 440, 1079, at once, on
# enemies). Silf le Rasboul Majeur gains 2 AP each time one is cast on him.   python engine/tools/AleaData/ap_removal.py
import json, os, sys
here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, here)
from d2o import D2O

common = os.path.join(os.environ['LOCALAPPDATA'], 'Alea', 'client-patched', 'data', 'common')
spells, levels = D2O(os.path.join(common, 'Spells.d2o')).all(), D2O(os.path.join(common, 'SpellLevels.d2o')).all()
enemy = lambda e: not e.get('targetMask') or 'A' in e['targetMask'].split(',')
takes = lambda l: any(e['effectId'] in (84, 101, 168, 440, 1079) and enemy(e) and (e.get('triggers') or 'I') == 'I' for e in l['effects'])
found = [i for i, s in sorted(spells.items()) if any(l in levels and takes(levels[l]) for l in s['spellLevels'])]
with open(os.path.join(here, '..', '..', 'data', 'alea-ap-removal.json'), 'w', encoding='utf-8') as f:
    json.dump({'source': 'Spells.d2o, SpellLevels.d2o (tools/AleaData/ap_removal.py): spells that try to take AP from an enemy', 'spells': found}, f, separators=(',', ':'))
print(len(found), 32439 in found)
