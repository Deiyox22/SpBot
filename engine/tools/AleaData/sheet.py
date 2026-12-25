"""Writes engine/data/alea-sheet.json for Alea, like tools/ZiaData/sheet.py does for Zia: the characteristics (name, category, order)
and the spells (icon, description) read from the Alea client's own tables, for the character sheet and the spells the site shows.
The spell pictures themselves are the client's d3spells/<iconId>.png (WebAssets.SpellPic).
    python engine/tools/AleaData/sheet.py"""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from d2o import D2O
from i18n import I

alea = os.path.join(os.environ['LOCALAPPDATA'], 'Alea')


def data(*parts):
    """A client file: the patched copy when Alea has one (client-patched only holds the tables it changed), the client's own otherwise."""
    patched = os.path.join(alea, 'client-patched', 'data', *parts)
    return patched if os.path.exists(patched) else os.path.join(alea, 'Client', 'data', *parts)


names = I(data('i18n', 'i18n_fr.d2i'))
chars = {str(k): [names(v['nameId']), v.get('categoryId', 0), v.get('order', 0)]
         for k, v in D2O(data('common', 'Characteristics.d2o')).all().items() if v.get('visible') and v.get('nameId')}
spells = {str(k): [v.get('iconId', 0), names(v['descriptionId']) if v.get('descriptionId') else '']
          for k, v in D2O(data('common', 'Spells.d2o')).all().items()}

path = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'data', 'alea-sheet.json'))
with open(path, 'w', encoding='utf-8') as f:
    json.dump({'characteristics': chars, 'spells': spells}, f, ensure_ascii=False, separators=(',', ':'))
print(len(chars), 'characteristics,', len(spells), 'spells written to', path)
