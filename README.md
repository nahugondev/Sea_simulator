# Sea Simulator

Simulation sous-marine en temps réel réalisée avec Unity 6 (URP).

> **🤖 Projet « AI Assisted »**
> Ce projet est développé avec l'aide d'outils d'IA, principalement **Claude** (Anthropic), connecté directement à l'éditeur Unity via MCP.
> L'objectif est d'explorer rapidement **jusqu'où il est possible d'aller** avec ce type d'outils en combinant mon expérience avec Unity et ma vision du projet.
> Une partie du code a été écrite par l'IA : je ne m'en attribue donc pas tout le mérite. Toutes les directives sur la façon de faire viennent de moi.

## Objectif

Créer une scène sous-marine vivante et crédible, étape par étape, pour un portfolio de simulation. **Projet orienté IA**

## Avancement

- [x] **Bancs de poissons** : des milliers de poissons de 16 espèces qui nagent en bancs séparés et fuient un prédateur
- [ ] **Fond marin** : relief naturel, comme façonné par le temps (érosion)
- [ ] **Vie sur le fond** : coraux, roches, relief
- [ ] **Ambiance sous-marine** : eau trouble, rayons de lumière et caustiques (faits) ; distorsion (à venir)

## Bancs de poissons

- Comportement de groupe de type *boids* (séparation, alignement, cohésion)
- **Voisins topologiques** : chaque poisson suit ses ~7 voisins visibles les plus proches, comme observé dans les vrais bancs et nuées
- Chaque poisson est traité comme une capsule (et non un point) pour éviter que les corps se chevauchent
- **Limites physiques** : rayon de virage minimal lié à la taille du corps, vitesse de croisière propre à chaque poisson
- **Nage « battement puis glisse »** : la queue bat plus vite quand le poisson accélère et se calme quand il glisse
- **Prédateur et fuite** : un requin (modélisé dans Blender par script, `Tools/Blender/build_shark.py`) chasse ; les poissons proches fuient sur les côtés, l'alerte se propage de voisin en voisin et le banc s'ouvre autour de lui
- **Plusieurs espèces** (16 pour l'instant, dont 14 poissons tropicaux) :
  - aucun poisson n'en traverse un autre, quelle que soit son espèce ;
  - un banc ne contient qu'une seule espèce : deux bancs de la même espèce peuvent fusionner, deux bancs d'espèces différentes s'évitent ou se croisent ;
  - l'alerte face au prédateur passe d'une espèce à l'autre ;
  - ajouter une espèce ne demande pas de code : un modèle 3D, un asset `FishSpecies` (modèle, taille, nage, comportement) et un `FishSchool` dans la scène
- Calcul en parallèle avec le **C# Job System** et **Burst**, avec une grille spatiale triée pour trouver les voisins rapidement
- Affichage de tous les poissons en quelques appels grâce au **GPU instancing**
- Nage animée directement dans le shader, pilotée par la simulation
- **Poissons-clowns et anémones** : les poissons-clowns ne nagent pas en bancs. Chaque petit groupe (un couple et quelques jeunes, 3 à 4 poissons) vit autour de sa propre anémone, s'y promène sans s'en éloigner, et plonge dans ses tentacules quand le requin approche au lieu de fuir au large. Le récif fait pousser exactement une anémone par groupe, sur la roche (rochers, pied des falaises, corniches), comme l'anémone à bulles (*Entacmaea quadricolor*) qui ancre son pied dans les crevasses. Le modèle est construit par script dans Blender (`Tools/Blender/build_anemone.py`) : 80 tentacules renflés en bulle, avec l'anneau blanc et la pointe rose de l'espèce ; elles ondulent dans le courant
- **Tailles réalistes** : chaque espèce a la longueur typique d'un adulte de l'espèce reconnue sur son modèle (de 7 cm pour une demoiselle à 30 cm pour un chirurgien voilier), et le requin celle d'un requin de récif (1,6 m). Les poissons repèrent le requin à quelques mètres, quelle que soit leur taille
- Vrais modèles 3D texturés : l'ondulation de la nage est appliquée par le shader, et chaque modèle est réorienté et mis à l'échelle automatiquement
- **Ombres légères** : les ombres des poissons sont calculées avec une version simplifiée de chaque modèle (environ 3,5 fois moins de triangles, générée par Unity), et les bords des ombres sont adoucis. Avec 20 000 poissons, une image prend environ 3,7 ms au GPU au lieu de 5 ms (RTX 5070 Ti, 1080p)

## Enclave

- Une enclave de falaises de calcaire érodé entoure la zone de nage, avec une marge : la roche n'y entre jamais
- Falaises générées par le code : grandes masses arrondies, poches creusées par l'eau, alcôves, sommet arrondi en plateau
- Contour irrégulier (baies et avancées) pour ne pas trahir la forme rectangulaire de la zone de nage
- **Crête irrégulière** : la hauteur des falaises varie le long du contour (pans hauts et bas, cols, quelques aiguilles), sans jamais descendre sous le haut de la zone de nage ni dépasser la surface
- **Corniches** : par endroits, la paroi forme des marches presque horizontales, comme d'anciens niveaux de la mer ; le plateau au-dessus redescend vers l'extérieur
- Sol de sable en dunes douces, avec des rochers posés dessus
- Textures réelles projetées sur les trois axes (triplanaire) avec l'éclairage PBR d'URP ; une seconde lecture de la texture à une autre échelle casse la répétition du motif
- Tous les réglages (taille, relief, contour, plateau) se font dans l'Inspector de l'objet `Enclave`
- Génération en parallèle (**C# Job System** + **Burst**) : environ 50 ms pour les 350 000 sommets de l'enclave, au lieu de 5 s, donc les réglages se voient presque instantanément
- **Les poissons nagent dans toute l'eau de l'enclave**, jusqu'aux falaises, au-dessus du sable et entre les coraux, sans jamais traverser la roche, l'épave ou un corail. Une grille 3D (*champ de distance*, cases de 50 cm) donne en chaque point la distance à la surface solide la plus proche ; chaque poisson la lit un peu devant lui pour tourner à temps, et ne la relit que lorsqu'il peut être près d'une surface. Construite une fois au lancement par des jobs Burst, elle coûte environ 0,2 ms par image avec 20 000 poissons (composant `SwimSpace` sur l'objet `Enclave`)

## Récif

- **Coraux et algues placés par le code**, au hasard mais selon des règles de croissance simples : massifs de coraux, prairies d'herbiers entre eux, préférence pour la lumière et la roche exposée plutôt que les creux
- Chaque espèce pousse là où elle vit en vrai : coraux tables sur les surfaces plates, gorgones sur les parois, herbiers sur le sable
- **Curseurs de densité** (coraux au sol, coraux sur les parois, algues) dans l'Inspector de l'objet `Reef`, avec un aperçu en direct
- Rien ne pousse dans la zone de nage ; une même graine redonne toujours le même récif
- **L'épave est colonisée** : coraux et éponges poussent sur sa coque, son pont et dans ses brèches (liste d'objets colonisables et curseur de densité dédiés)
- **Ombres légères** : comme pour les poissons, les coraux massifs (cerveau, table, éponges) projettent l'ombre d'une version simplifiée de leur modèle ; les formes fines (branches, gorgones) gardent leur modèle complet pour ne pas perdre leur silhouette
- Placement calculé en parallèle (**C# Job System** + **Burst**) : environ 25 ms pour des milliers de colonies
- Herbiers et algues générés par le code ; ils ondulent dans le courant, comme les gorgones
- Affichage en **GPU instancing**, avec les mêmes caustiques que le reste du décor ; le récif coûte environ 1,3 ms par image

## Lumière et eau

- **Caustiques** : le filet de lumière mouvant que les vagues projettent sur le sable, la roche et les poissons. Un seul motif, calculé une fois par image, est partagé par tout le décor
- **Rayons de lumière** dans l'eau, accordés aux caustiques : ils tombent sur les lignes claires du sable, et les falaises et les bancs de poissons les coupent
- **Poissons éclairés selon leur place dans le banc** : le dessus d'un banc dense reste clair, son cœur et son dessous sont plus sombres
- **Eau trouble** : la lumière est absorbée couleur par couleur (le rouge disparaît en premier), les objets lointains s'adoucissent et virent au bleu-vert, et l'eau est plus claire vers la surface
- Le tout coûte environ 0,5 ms par image avec 20 000 poissons
- Réglages sur l'objet `UnderwaterLight` de la scène

## Menu en jeu

- La touche **Tab** ouvre un panneau de réglages sur le côté (en anglais) ; une petite touche « Tab · Settings » rappelle en permanence comment l'ouvrir
- Réglages en direct : nombre de poissons (total et par espèce), requins, cohésion des bancs, distance aux roches, taille de la zone et des falaises, densité des coraux et des algues, eau et lumière, caméra, vitesse de la simulation et pause
- Chaque réglage modifié peut être remis à sa valeur d'origine (petite flèche), une info-bulle explique ce qu'il change, et un graphique montre le temps de chaque image
- **Suivre un animal** : viser un poisson (ou le requin) avec le point au centre de l'écran et cliquer, ou choisir une espèce dans le menu ; la molette règle la distance, la souris tourne autour, Échap le lâche
- Les espèces ont leur nom anglais et leur nom scientifique
- Interface en **UI Toolkit** : la mise en page (UXML) et le style (USS) sont séparés du code, et les réglages sont décrits dans une simple table

## Crédits

- Textures de roche (*Rock Pitted Mossy*) et de sable (*Sand 01*) : [Poly Haven](https://polyhaven.com), licence CC0

## Le projet

**Caméra :** la souris oriente la vue (le curseur est capturé ; Échap le libère, un clic dans la scène le reprend), ZQSD pour se déplacer, A/E pour descendre/monter, Maj pour accélérer, molette pour régler la vitesse.

Les bancs sont regroupés sous l'objet `FishSchools` de la scène : chaque `FishSchool` définit une espèce et un nombre de poissons. Tous les bancs partagent une seule zone de nage, réglée sur l'objet `Enclave` (la marge où les poissons font demi-tour se règle sur `FishSimulation`). L'apparence et le comportement de chaque espèce se règlent dans son asset (`Assets/Simulation/Fish/Species/`), et les prédateurs sur l'objet `Predator`, rangé sous `Predators` (son réglage *Count* fixe le nombre de requins).

La scène principale est `Assets/Scenes/Reef.unity`. Des tests automatiques (grille spatiale, mise en forme des modèles de poissons) se lancent depuis *Window > General > Test Runner*, onglet *EditMode*.

**Mesurer les performances :** dans un build Windows de la scène, lancer `SeaSim.exe -fishbench 12550,20000 -benchout resultats.csv`. Pour chaque nombre de poissons, le benchmark mesure le temps CPU et GPU par image et le temps de simulation, avec tout activé puis en coupant chaque réglage tour à tour (ombres, cascades, SSAO, eau). Ajouter `-benchshots dossier` enregistre en plus une capture de la même image pour chaque réglage d'ombres.
