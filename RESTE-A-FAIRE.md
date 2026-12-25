# SpBot : ce qu'il reste à faire

État au 24 décembre 2026.

## 1. À activer : un redémarrage suffit

- [ ] **Clé et trousseau au PNJ d'un donjon.** Dans une salle sans monstres, le bot prend d'abord une réponse gratuite, puis le trousseau, puis la clé du sac. C'est codé et testé, mais fait après le dernier redémarrage de l'app (16 h 33).

## 2. Déjà actif, à vérifier en vrai

Ces points marchent au simulateur ou avec des messages rejoués. Ils n'ont pas encore été confirmés en jeu.

- [ ] **Klime** : 14 victoires sur 18 au simulateur avec la mule. Pas rejoué en jeu depuis.
- [ ] **PNJ des donjons** : Harebourg, Tanière Givrefoux, Gelaxième Dimension, Halouine, Eliocalypse, Mémoire d'Orukam, Souvenir d'Imagiro.
- [ ] **Double de la Reine Amirukam** : il doit se tuer avec son propre sort.
- [ ] **Capture et coffre automatiques** au boss sur RetroZia.
- [ ] **Tour des compagnons** sur MultiZia, dans un vrai combat.

## 3. Boss à régler

### Le bot n'arrive pas à blesser le boss (priorité)

| Donjon | Défaites relevées | Ce qu'on sait |
|---|---|---|
| Forgefroide de Missiz Frizz | 5 | Tous les monstres sont invulnérables. D'après le client, pousser un combattant lève la protection de ceux alignés avec lui pendant 1 tour. Le bot abandonne après 3 tours. |
| Tanière Givrefoux (Tengu) | 5 | La règle existe et gagne au simulateur, mais pas en jeu. À comparer avec les combats enregistrés. |
| Antre du Kralamoure Géant | 5 | 900 % de résistance partout. La clé est du côté de ses 4 sortes de tentacules. Un seul type est apparu dans le combat relu. |
| Sanctuaire de Torkélonia | 2 | Tous protégés par « Protégé d'Ixchélonia ». Le sort « Appel de la lune » enlève cette protection : reste à trouver quand. |
| Salons privés de Klime | 3 | Nouvelle règle active, voir la partie 2. |

### L'équipe meurt en combat

Il faut mieux jouer ou être plus fort. La mule à 55 PV n'aide pas, et une règle ne suffira peut-être pas.

- [ ] Arbre de Mort (mort au 1er tour)
- [ ] Belvédère d'Ilyzaelle (3 tours)
- [ ] Manoir des Katrepat (3 à 4 tours)
- [ ] Trône de la Cour Sombre (3 à 4 tours)
- [ ] Palais du roi Nidas (9 tours)
- [ ] Défi du Chalœil (7 à 15 tours)
- [ ] Bataille de l'Aurore Pourpre (3 à 8 tours)

### Sautés par la Table, à faire à la main

- [ ] **Tal Kasha** : sa règle est écrite, mais la Table saute encore le donjon. Il faut le retirer de la liste des donjons sautés.
- [ ] **Tour de Solar** : le tuer sous Nécronyx, sinon l'équipe meurt.
- [ ] **Rituel de Kabahal** : le placer à côté d'un de ses bras.
- [ ] **Autel de la Déchireuse** : utiliser la Réaction Saisonnière avec le bon monstre.
- [ ] **Demeure des Esprits (Koumiho)** : tuer les 2 flammes dans le même tour.
- [ ] **Croquanterie (Croqueleur)** : lui faire invoquer 4 Pépites, puis les tuer au corps à corps.
- **Founoroshi** : reste à la main.

### Pour plus tard

Comte Harebourg, Tanukouï San, Ombre, Silf, Maître des Pantins, Mantiscore, Obsidiantre, Tynril, Corruption, Koulosse, Servitude, Dazak.

La liste à jour est dans l'app, carte « Donjons à améliorer » : le bot y ajoute lui-même chaque échec.

## 4. Tests à réparer

- [ ] Le test « Table » a 5 échecs. Il a les mêmes avec le code d'avant, et la cause n'est pas encore cherchée.
- [ ] Les tests « loop » et « Nileza » échouent aussi depuis plus longtemps.

## 5. Mise à jour pour Jordan

- [x] Version v2026.12.24.2 publiée le 24/12/2026 : Klime, les PNJ, la Table et la liste des donjons y sont.

## 6. Idées proposées, pas encore décidées

- [ ] Règles de combat « Si… alors… » écrites par le joueur.
- [ ] Profils de combat, à changer selon la situation et à partager.
- [ ] Bouton « Tester » qui lance le simulateur depuis l'app.
- [ ] Arrêt automatique après plusieurs morts de suite.

## 7. Avant de vendre SpBot

- [ ] Le paiement (9,99 € pour 1 serveur, 14,99 € pour 2). Rien n'existe encore, c'est gratuit pendant la bêta.
- [ ] Activer la limite du nombre de serveurs : elle est codée mais éteinte.

## 8. Mis de côté

- **Auralis** : en pause à ta demande.

## Ordre conseillé

1. Redémarrer l'app pour la clé.
2. Remettre Tal Kasha dans la Table (rapide).
3. Frizz, Tengu, Torkélonia, puis Kralamoure.
4. Vérifier Klime et les PNJ en jeu.
5. Publier la version pour Jordan.
