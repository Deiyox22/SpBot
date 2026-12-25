# Writes data/alea-fight-states.json: every fight state of the game with its name and what it forbids (SpellStates.d2o), and the monsters
# that cannot be pushed, carried or swapped (Monsters.d2o). data/alea-states.json (invulnerabilities only) stays as it is: relays read it.
#   python engine/tools/AleaData/states.py <folder of d2o.py and i18n.py>
import json, os, sys
sys.path.insert(0, os.path.abspath(sys.argv[1]))
from d2o import D2O
from i18n import I

base = os.path.join(os.environ['LOCALAPPDATA'], 'Alea', 'client-patched', 'data')
names = I(os.path.join(base, 'i18n', 'i18n_fr.d2i'))
FLAGS = {'preventsSpellCast': 'noSpell', 'preventsFight': 'noFight', 'cantDealDamage': 'noDamage', 'cantBeMoved': 'fixed', 'cantBePushed': 'noPush',
         'cantSwitchPosition': 'noSwap', 'incurable': 'noHeal', 'cantTackle': 'noTackle', 'cantBeTackled': 'free',
         'invulnerable': 'invulnerable', 'invulnerableMelee': 'invulnerableMelee', 'invulnerableRange': 'invulnerableRange'}
states = {}
for key, s in D2O(os.path.join(base, 'common', 'SpellStates.d2o')).all().items():
    one = {'name': names(s.get('nameId', 0)) or '?'}
    kept = [short for flag, short in FLAGS.items() if s.get(flag)]
    if kept:
        one['is'] = kept
    if s.get('isSilent'):
        one['silent'] = True
    states[str(key)] = one
monsters = {}
for key, m in D2O(os.path.join(base, 'common', 'Monsters.d2o')).all().items():
    no = [short for flag, short in (('canBePushed', 'push'), ('canBeCarried', 'carry'), ('canSwitchPosOnTarget', 'swap')) if m.get(flag) is False]
    if no:
        monsters[str(key)] = no
out = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'data', 'alea-fight-states.json')
with open(out, 'w', encoding='utf-8') as f:
    json.dump({'source': 'SpellStates.d2o and Monsters.d2o: every state, what it forbids; what cannot be done to a monster', 'states': states, 'cannot': monsters}, f, ensure_ascii=False, separators=(',', ':'))
print(len(states), 'states', len(monsters), 'monsters', os.path.getsize(out))
