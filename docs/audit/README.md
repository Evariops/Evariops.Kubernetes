# Audit de performance

> **Statut : terminé.** 135 constats en sept lots, dont 14 bogues, tous reproduits ou mesurés. Commencer par la [synthèse](#synthèse).
>
> **Les 14 bogues sont corrigés depuis**, chacun avec un test qui échoue sur le code audité. Chaque constat concerné dit comment.
>
> **Les budgets d'allocation manquants (TOU-1 à TOU-3) et les gains rapides de la [section 2](#2-gains-rapides--peu-de-lignes-effet-mesuré) sont faits**,
> avec les mesures d'après. Les autres chantiers et les points à trancher ne sont pas commencés. Le corps du rapport décrit toujours
> le commit audité.

Commit audité : `366e997`. Date : 2026-12-22.

## Les lots

| # | Lot | Périmètre | Rapport | État |
|---|---|---|---|---|
| 1 | Client : transport et informers | `Client/*.cs`, `Authentication`, `Internal`, `Diagnostics`, `Informers`, `Watch` | [01](01-client-transport.md) | **terminé** |
| 2 | Client : données | `Client/Models` (générés compris), `Patches`, `Yaml`, `tools/ModelGenerator` | [02](02-client-donnees.md) | **terminé** |
| 3 | Moteur opérateur | `Evariops.Kubernetes/Operators`, `Internal`, `Diagnostics` | [03](03-operateurs.md) | **terminé** |
| 4 | Coordination et périphérie | `Coordination`, `Certificates`, `Pods`, `Admission`, racine du paquet | [04](04-coordination.md) | **terminé** |
| 5 | Manifests, générateurs, analyseurs | `Manifests`, `SourceGeneration`, `Client.SourceGeneration` | [05](05-generateurs.md) | **terminé** |
| 6 | Hosting et Testing | `Evariops.Kubernetes.Hosting`, `Evariops.Kubernetes.Testing` | [06](06-hosting-testing.md) | **terminé** |
| 7 | Tests, bancs, samples, outils, CI | `tests`, `bench`, `samples`, `tools`, `.github`, configuration de build | [07](07-tests-outils.md) | **terminé** |

## Méthode

- **Lecture** intégrale des fichiers écrits à la main. Les modèles générés (`Models/Generated`, 17 847 lignes) sont audités par leur
  générateur, par leur IL et par mesure, puisqu'ils sortent tous des mêmes gabarits.
- **IL** : les quatre assemblies livrées sont désassemblées en `net11.0` Release (585 989 lignes).
- **Mesure** : octets par `GC.GetAllocatedBytesForCurrentThread()`, déterministes ; temps au meilleur de plusieurs séries, donnés en
  ratio avant/après. La machine est un conteneur partagé de 4 cœurs : les temps absolus n'ont pas de valeur de référence.
- **Outils** : SDK 11.0.100, runtimes 10.0.16 et 11.0.0, `ilspycmd` 11.3. Compilation avec `NuGetAudit=false` : le flux GitHub Packages
  privé n'est pas joignable d'ici. Aucun autre écart avec la configuration du dépôt.

Chaque constat dit comment il est établi : **mesuré**, **IL** ou **lecture**.

## Point de départ, mesuré

Les budgets de `tests/Evariops.Kubernetes.Allocations.Tests` sont reproduits et confirment `docs/performance.md`.

| Opération | .NET 11.0.0 | .NET 10.0.16 |
|---|--:|--:|
| File : ajout, prise, fin d'une clé connue | 0 B | 0 B |
| Passe inactive, les deux modèles | 0 B | 0 B |
| Événement `MODIFIED` lu, hors objet | 0 B | 0 B |
| `BOOKMARK` lu | 40 B | 40 B |
| `GET V1Pod`, hors plancher HTTP et objet | 1 224 B | 1 216 B |
| `PATCH V1Lease`, hors plancher et objet | 1 552 B | 1 544 B |
| Patch de fusion gardé | 376 B | 376 B |
| Page de liste, par octet lu (100 Ko et 1 Mo) | 4,23 B | 4,23 B |
| Page de liste de 4 Mo, par octet lu (parseur hors budget) | 12,63 B | 12,63 B |

## Synthèse

**La bibliothèque est déjà bien tenue.** Les 0 octet annoncés sur la file, la passe inactive et la distribution d'un événement sont vrais. Ce qui
reste à gagner est là où les budgets ne regardent pas : les requêtes asynchrones, ce qui est décodé puis jeté, l'admission, les workers
qui attendent, et une dizaine d'algorithmes quadratiques.

### 1. Les bogues d'abord

Tous corrigés depuis. La dernière colonne est ce que l'audit proposait ; ce qui a été fait est dans chaque constat.

| Constat | Ce qui arrivait | Correction proposée |
|---|---|---|
| [OPE-1](03-operateurs.md) | Un délai de plus de 15 min 22 s (`RequeueAfter` d'une heure, par exemple) fait tourner la file à vide, 241 % d'un cœur mesurés, tant que l'échéance est à plus de 15 min 22 s | une dizaine de lignes, essayée |
| [HOS-2](06-hosting-testing.md) | Certificat de webhook absent ou faux : le pod est « Ready », toutes les connexions sont coupées | ouvrir au démarrage |
| [COO-4](04-coordination.md) | Certificat monté valide quelques secondes plus tard : refusé pour toujours | réessayer à `NotBefore` |
| [OPE-23](03-operateurs.md) | Période d'amortissement nulle : `DivideByZeroException`, un worker meurt | refuser à la construction |
| [OPE-10](03-operateurs.md) | `StatusWriter` garde 253 B par ressource, même supprimée | appeler `Forget` |
| [CLI-3](01-client-transport.md) | Cent attentes annulées retiennent le suivant 5 s au lieu de 50 ms | rendre le jeton |
| [HOS-5](06-hosting-testing.md) | Le niveau de journal par catégorie est ignoré | interroger la bonne catégorie |
| [GEN-1](05-generateurs.md), [GEN-2](05-generateurs.md) | Comparaison de manifestes : fausse dérive, ou vraie dérive cachée | apparier par la bonne clé |
| [DAT-5](02-client-donnees.md) | Une quantité se lit mais ne s'écrit pas : `OverflowException` | arrondir avant d'écrire |
| [OPE-22](03-operateurs.md) | `ChangeRelay<T>.Pending` lève toujours | compter à part |
| [TST-1](06-hosting-testing.md), [TST-9](06-hosting-testing.md), [TST-10](06-hosting-testing.md) | Faux serveur : pages fausses, exception au lieu d'un 400, faute prise par une autre requête | voir le lot 6 |

### 2. Gains rapides : peu de lignes, effet mesuré

Tous faits depuis. « Obtenu » est mesuré sur le code livré, « Attendu » est ce que le prototype ou le calcul de l'audit donnait.

| Constat | Changement | Attendu | Obtenu |
|---|---|---|---|
| TOU-15, CLI-6 | `runtime-async=on` en `net11.0` | −14 à −22 % d'octets par requête, `Evariops.Kubernetes.dll` −15 % | −12 à −20 % hors plancher et objets, −15 % |
| CLI-2 | fenêtre HTTP/2 de 1 Mio, une ligne | page de 1 Mio ×1,7 à 1 ms d'aller-retour, ×3,7 à 20 ms | la fenêtre est vérifiée par un test ; le débit n'est pas remesuré |
| HOS-6 | un `IWebProxy` de vingt lignes au lieu de `WebProxy` | binaires AOT −7,0 % et −5,9 % | avec le reste de la liste, −8,1 % (agent) et −6,8 % (opérateur) |
| DAT-8 | parcourir les deux objets de front dans `MergePatch.Diff` | ×8,5 à 100 clés, ×327 à 4 000 | ×176 à 4 000 ; dans un autre ordre, ×60 |
| DAT-19 | tenir la ligne courante dans `YamlReader` | JSON de 267 Ko : 540 → 6,3 ms | 258 Ko : 172 → 8,9 ms |
| OPE-12 | comparer d'abord à la même place | 1 000 clés : 7,3 ms → 30 µs | 1 000 clés : 2,16 ms → 7 µs ; 10 clés : 0,70 → 0,20 µs |
| COO-3 | réutiliser parseurs et tampons d'une admission | 65 808 → 12 480 B par mutation | revue de 1,2 Ko : 52 024 → 10 600 B |
| HOS-4 | lire le corps dans un tampon loué | 17 736 → 40 B pour une revue de 1 Ko | webhook complet, COO-3 compris : 57 264 → 10 880 B |
| COO-5 | regarder la cible de `..data` avant de lire les fichiers | 4 300 → 432 B par scrutation, clé privée plus recopiée | 4 360 → 440 B |
| OPE-11 | un arbre de formes au lieu de relectures | 400 éléments : 34,9 ms et 33 Mo → 0,3 ms et 1,2 Ko | 17,9 → 0,29 ms, 33,4 Mo → 1 472 B |
| CLI-11, COO-10 | demander les métadonnées seules sur un `PATCH` typé ainsi | un Secret ne revient plus en entier | vérifié contre un vrai API server |
| HOS-1 | faire attendre l'informer et réveiller l'installeur | premier démarrage 2 042 → 490 ms (médianes) | 2 234 → 381 ms (médianes) |

### 3. Chantiers, par ordre de rendement

1. **Fait** : **étendre les budgets d'allocation avant d'optimiser** (TOU-1, TOU-2, TOU-3). Une requête réelle coûte environ deux fois ce que le budget
   mesure, et l'admission n'en a aucun. Sans cela, ni les gains ci-dessus ni leur perte ne se verraient.
2. **Des codecs émis par `ModelGenerator`** (DAT-17). Une seule cause derrière DAT-1, 2, 7, 9, 13 et 14. Mesuré sur un pod de 7 Ko : 21 219 → 8 002 B
   et −39 % de temps par événement ; cache de 10 000 pods, 121 → 80 Mo ; `DeepCopy` 26 → 3,3 µs. C'est le plus gros gain du rapport.
   Sauter `managedFields` (CLI-1, DAT-1) peut se faire seul, avant le reste.
3. **La file sans sémaphore** (OPE-3, 5, 6). Réveiller un worker : 653 → 0 B, 11 → 4,4 µs. Prototype complet, toute la suite passe.
4. **Le statut** (OPE-8, OPE-9). Sérialiser le statut seul : 16,3 → 0,40 µs quand rien ne change, sur un `Deployment` de 8 conteneurs.
5. **Les générateurs dans l'IDE** (GEN-3, 4, 5, 15). Un CRD qui embarque un modèle de pod : 27 268 → 1 993 Kio par frappe.
6. **La mémoire résidente du client** (CLI-7 à CLI-10) : watch au repos 66 Ko → 520 B, première page de liste, parseurs jamais rendus.

### 4. À trancher avant la 0.1.0

- **DAT-16** : remplacer `Dictionary` par une table compacte pour les labels change l'API publique. Après publication, ce sera trop tard.
- **CLI-D2** : le limiteur à 20 requêtes/s, actif par défaut, plafonne un opérateur à environ 7 changements par seconde. Recommandation : l'éteindre
  par défaut.
- **COO-1** : 183 `GET` par agent qui attend son certificat, soit 2 000 requêtes/s pour 1 000 agents (calculé). Le remède complet demande
  le verbe `watch` dans le RBAC fourni.
- **TOU-9** : l'exemple officiel écrit son ConfigMap à chaque passe. Chaque utilisateur le recopiera.

### 5. Essayé, et à ne pas faire

`OptimizationPreference=Speed`, `x86-64-v3`, changer de mode de GC, `SkipLocalsInit`, `StackTraceSupport=false`, le partage des sous-arbres après décodage, le découpage du
verrou de la file, et raccourcir `DrainTests` : aucun gain mesurable, ou un prix trop élevé. Le détail est dans la section « Challengé et conservé »
de chaque lot.

### Ce que ces chiffres valent

- **Prototypes** : ceux de [`prototypes/`](prototypes/README.md) (file, admission, certificats montés, baux, démarrage, proxy, faux serveur) sont passés
  ensemble par les suites du dépôt. Les autres, dont ceux du lot 2 et du statut, ne sont vérifiés que par leurs propres sondes.
- **Temps** : la machine est partagée. Lire les rapports, pas les microsecondes. Les octets, eux, se reproduisent.
- **Doublons** : quelques constats sont vus de deux lots (CLI-1/DAT-1, CLI-5/TOU-1, CLI-6/TOU-15, CLI-11/COO-10, CLI-14/DAT-2, CLI-D4/DAT-9). Le compte
  de 135 les inclut.
- **Écart entre bancs** : le réveil d'un worker est mesuré à 653 B par le lot 3 (tout le processus) et à 360 B par le lot 7.
- **Non lu ligne à ligne** : 319 des 350 modèles générés, comparés au gabarit par script ; `swagger.json`, les `packages.lock.json`, les `PublicAPI.*.txt` et les références de
  `bench/profiles`, survolés ; les codecs émis par SimdJson, échantillonnés. SimdJson lui-même est hors périmètre.
- **Non essayé** : arm64, `Contract.Tests` en tant que projet (le binaire AOT a rejoué la même suite de contrat contre un API server 1.38.0), un vrai cluster
  chargé, Visual Studio.
- **Hors lots** : les deux `BannedSymbols.txt` sont relus. `WebProxy` et `Regex` y sont ajoutés depuis (HOS-6).
