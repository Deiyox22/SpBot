import pickle,json,sys,io,contextlib
from pair import blocks
keep={'teleportation','spell','roleplay','npc','job','inventory','interactive_element','gamemap','game_action','fight','fight_preparation','element','dungeon','dialog','context','character','challenge','map'}
o={n.split('.')[-1]:f[5:-6] for f,ks,ns in blocks if f[5:-6] in keep for n in ns}
print(len(o)); json.dump(o,open(sys.argv[1]+'/src/A2B.Auralis/recorded.json','w'),indent=0)
# kept with the source: what this work found
