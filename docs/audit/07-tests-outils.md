# Lot 07 — Tests, bancs, samples, outils, CI

> Le filet est réel : 0 B est tenu et vérifié sur la file, la passe inactive, le statut inchangé, l'événement lu et distribué, et la CI
> rend son verdict en 3 minutes pour un budget de 5. Mais l'instrument ne voit que le cas favorable : requêtes synchrones, une clé, un
> abonné, un thread, JIT. Il ignore la moitié du coût d'une requête réelle, tous les verbes sauf deux, l'admission, et la contention.
> Les samples, que les utilisateurs copieront, laissent le GC serveur et tous les réglages AOT à leur valeur par défaut.
> Côté durée, un seul test (rafale de 800 tâches qui tournent à vide) et deux chaînes séquentielles font l'essentiel de l'attente.

## Constats

### TOU-1 — Les budgets par requête ne mesurent que des requêtes synchrones : la moitié du coût réel est invisible
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs:54-71` (refuse tout ce qui ne finit pas dans l'appel), `:78-93`
  (`Task.FromResult`) ; même angle mort dans `bench/profiles/Handlers.cs`
- **Gravité** : haute     **Chemin** : chaud (par requête)
- **Preuve** : mesuré, `GC.GetTotalAllocatedBytes(true)`, 10 000 appels, moindre de 3 séries, .NET 11
- **Coût actuel** : octets au-dessus du plancher du gestionnaire (corps lu compris) et de l'objet :

  | | synchrone (ce que voit le budget) | en-têtes et corps asynchrones (la production) | rapport |
  |---|--:|--:|--:|
  | `GetAsync<V1Pod>` | 1 016 B | 2 221 B | ×2,2 |
  | `PatchAsync<V1Lease>` | 1 344 B | 2 494 B | ×1,9 |
  | `ReplaceAsync<V1Lease>` | 1 344 B | 2 481 B | ×1,8 |
  | `CreateAsync<V1Lease>` | 1 312 B | 2 432 B | ×1,9 |
  | `ApplyAsync<V1Lease>` | 1 720 B | 2 863 B | ×1,7 |
  | `LeaderElector.RenewAsync` | 1 344 B | 2 647 B | ×2,0 |
  | `OptimisticUpdateAsync` (2 requêtes, 3 objets) | 2 184 B | 4 498 B | ×2,1 |
  | `StatusWriter` changé, total | 3 496 B | 5 528 B | ×1,6 |

  Le budget « renouvellement : 0 B au-dessus du replace » est faux en production : 166 B de plus (2 647 − 2 481), la boîte de
  `RenewAsync`. Recoupe CLI-3 (lot 01, même ordre de grandeur sur `GET` et `PATCH`).
- **Proposition** : garder les budgets synchrones (déterministes à l'octet), en ajouter un par verbe avec un gestionnaire qui rend la main :
  ```csharp
  // Collection ProcessWide (DisableParallelization), comme EventAllocationTests.
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
  { await Task.Yield(); return Answer(); }            // corps : StreamContent d'un Stream dont ReadAsync fait Task.Yield()
  ...
  long before = GC.GetTotalAllocatedBytes(precise: true);
  for (int i = 0; i < 10_000; i++) await op();
  Assert.InRange((GC.GetTotalAllocatedBytes(true) - before) / 10_000.0 - floor - size, 0, budget);
  ```
  Marge de 5 % : le bruit d'une série à l'autre est de quelques dizaines d'octets. Sans ce test, une amélioration des machines à états
  (CLI-4) ne se voit pas, et une régression non plus.

### TOU-2 — La division entière laisse passer jusqu'à 1 999 octets par série sous un budget « 0 B »
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs:28`, `WatchAllocationTests.cs:71` (une seule série),
  `EventAllocationTests` dans `OperatorAllocationTests.cs:209` (64 Ko tolérés pour 10 000 événements)
- **Gravité** : moyenne     **Chemin** : chaud
- **Preuve** : mesuré avec une copie exacte de `Measure.Bytes` : une opération qui alloue 24 B tous les 25 appels, ou 1 976 B tous les
  1 999 appels, est annoncée à **0 B** et passe.
- **Coût actuel** : le moindre de trois séries écarte en plus tout ce qui n'arrive qu'une fois par série. Une croissance amortie
  (dictionnaire, file, anneau de trace), une boîte sur un chemin d'une passe sur 100 : invisibles. Le « 0 B » du tableau de
  `docs/performance.md` veut dire « moins de 1 B en moyenne ».
- **Proposition** : `Measure.Total(op, n)` qui rend le total d'une série ; pour les budgets nuls, `Assert.Equal(0, total)` sur la
  meilleure des trois. Mesuré ici sur la distribution d'un `MODIFIED` (20 000 événements) : total exactement 0, donc le test tient.

### TOU-3 — Vingt chemins chauds n'ont aucun budget, dont l'admission à 41 Ko par revue
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/*` : 21 tests, qui couvrent `GET`, `PATCH`, le renouvellement, la file sans attente,
  la passe inactive, le statut inchangé, l'événement `MODIFIED`, le `BOOKMARK`, l'Event agrégé, deux constructions de patch, trois listes
- **Gravité** : haute     **Chemin** : chaud
- **Preuve** : mesuré pour ceux-ci (sonde sur les mêmes assemblies) :

  | Chemin sans budget | Mesuré |
  |---|--:|
  | `AdmissionHandler.MutateAsync`, pod de 947 B | **41 448 B** (44 B par octet reçu) ; 147 528 B pour 2,7 Ko (54 B par octet) |
  | `AdmissionHandler.ValidateAsync`, le même | 7 872 B (objet : 3 352 B) |
  | `StatusWriter.WriteAsync` avec un changement, requête asynchrone | 5 528 B |
  | `WorkQueue.GetAsync` qui attend, puis se réveille | 360 B par réveil |
  | Informer : `ADDED` d'une clé nouvelle (cache, index, un abonné) | 452 B hors objet |
  | Informer : `ADDED`/`DELETED` alternés d'une même clé | 44 B |
  | Informer : `MODIFIED` qui change la clé d'index | 32 B |
  | Informer : 3 abonnés au lieu d'un | 0 B |

  Cause du premier : trois `new SimdJsonParser()` par revue (`src/Evariops.Kubernetes/Admission/AdmissionHandler.cs`,
  `JsonPatchDiff.Create`), l'objet désérialisé trois fois et sérialisé deux. Un webhook mutant répond à chaque création : c'est le chemin
  le plus cher du dépôt par appel, et rien ne le surveille (détail et correction : lot 04).
- **Non mesurés et non surveillés** (lecture) : `DELETE`, listes paginées par `EnumerateAsync`, `GetMetadataAsync`, relist et sa
  différence, `OptimisticPatchAsync`, routage `Owns`, `CacheEdgeSource`, `ChangeRelay`, limiteur de débit sous attente, 401/429 et
  reprises, télémétrie écoutée (activité et compteurs), exec, `CasRegister`, `LeaseManager`, `ExecutionEpoch`, middleware HTTP de
  `Hosting` (webhook complet, compteurs de `RequireLeader` et du drain).
- **Proposition** : un `[Theory]` par famille dans `Allocations.Tests`, budgets posés à la valeur mesurée. Priorité : admission (validate
  et mutate, 1 Ko et 50 Ko), statut changé, `ApplyAsync`, réveil de la file, `ADDED`, télémétrie écoutée. Coût : moins d'une seconde.

### TOU-4 — « L'objet » est exclu de tous les budgets, alors qu'il fait l'essentiel des octets
- **Où** : `ClientAllocationTests.cs:122` et `:135` (`total − objet`), `:141-144` (`Object_sizes` n'affirme rien),
  `WatchAllocationTests.cs:31`
- **Gravité** : moyenne     **Chemin** : chaud
- **Preuve** : mesuré : `V1Pod` 3 352 B, `V1Lease` 608 B, `V1Deployment` de test 1 200 B, contre 0 B de surcoût par événement
- **Coût actuel** : un événement de watch, c'est l'objet et rien d'autre. Si le générateur ajoute une propriété ou une liste vide par
  défaut, les octets par événement montent et tous les tests restent verts, puisque le surcoût se calcule contre l'objet du moment. Seul
  `bench/profiles` (nocturne, `watch-storm`, +10 %) le verrait.
- **Proposition** : `Assert.InRange(ObjectSize<V1Pod>(PodJson), 0, 3_352)`, et de même `V1Lease` 608 et l'objet du watch 1 904. Ces
  valeurs sont exactes ; elles ne bougent que par une décision (DAT-1, DAT-2), et c'est alors un progrès à figer.

### TOU-5 — Des budgets « avec 10 % de marge » sur des valeurs déterministes : +8 B déjà passés sans bruit
- **Où** : `ClientAllocationTests.cs:185-197`
- **Gravité** : basse     **Chemin** : chaud
- **Preuve** : mesuré : `GET` 1 216 / 1 224 B pour un budget de 1 344, `PATCH` 1 544 / 1 552 pour 1 664, patch de fusion 376 pour 448,
  page 4,23 et 4,63 B/octet pour 5. `docs/performance.md:32-33` et le commentaire `:182` donnent 1 208 / 1 216 et 1 536 / 1 544 : +8 B
  sur les quatre, que rien n'a signalés.
- **Coût actuel** : la marge vaut une allocation de 120 B par requête, une boîte de machine à états entière.
- **Proposition** : la mesure est déterministe pour un runtime donné, donc l'égalité par TFM (`#if NET11_0_OR_GREATER`), et le chiffre
  du runtime à côté. Un correctif du runtime qui la déplace fera échouer la PR de `renovate`, qui met alors le chiffre à jour : c'est
  le but. `A_page_whose_parser_exceeds_the_budget_is_not_kept` (`:71-78`) publie 12,63 B/octet sans rien en affirmer : à borner aussi.

### TOU-6 — Aucun banc de débit ni de contention, et `BenchmarkDotNet` épinglé pour rien
- **Où** : `Directory.Packages.props:28` (`BenchmarkDotNet` 0.15.8, référencé par aucun projet), `bench/profiles/Program.cs`
- **Gravité** : moyenne     **Chemin** : chaud
- **Preuve** : lecture (grep de tous les `.csproj`) ; seul `idle-passes` fait tourner 4 workers, les neuf autres scénarios sont
  séquentiels sur un thread
- **Coût actuel** : rien ne mesure le verrou de `WorkQueue` à 16 workers, N requêtes concurrentes sur le limiteur et `RequestUri`,
  les lectures du cache pendant une rafale d'événements, `DrainCoordinator.Enter` sous charge, ni N webhooks concurrents. Ce sont les
  endroits où un verrou ou un faux partage ne se voit pas dans un profil mono-thread.
- **Proposition** : retirer la ligne inutile (sa mise à jour par `renovate` coûte une CI) ou s'en servir ; ajouter à `bench/profiles`
  des scénarios `--threads N` comparés à N=1 sur la même machine : le ratio de passage à l'échelle est stable là où un temps absolu ne
  l'est pas, et peut donc bloquer.

### TOU-7 — `bench/profiles` accepte un doublement du CPU, et ne le regarde que la nuit
- **Où** : `bench/profiles/check.sh:27` (opérateur 300 %) et `:47-48` (`--by cpu --fail-above 100%`), `Handlers.cs` (flux du watch qui
  remplit toujours le tampon, synchrone), `Program.cs:148-151` (fin par interrogation toutes les 10 ms)
- **Gravité** : moyenne     **Chemin** : chaud
- **Preuve** : lecture ; référence `watch-storm` : 37 % des échantillons hors de tout cadre (profileur 267 ms, GC et runtime 276 ms sur 1,61 s)
- **Coût actuel** : une régression de +90 % du CPU par événement passe. Le meilleur cas du flux (toujours 64 Ko prêts) cache le coût d'un
  événement par lecture réseau, qui est le cas normal d'un cluster calme. `status-unchanged` recopie l'objet à chaque tour : cette copie
  domine ses 1,24 µs.
- **Proposition** : à côté d'evprof, compter les instructions (`perf stat -e instructions:u`, bruit sous 1 %) avec un seuil de 5 % ; une
  variante `watch-trickle`, un événement par `ReadAsync`. Le seuil en octets (10 %) peut descendre à 1 % : le commentaire `:25-26` dit
  lui-même qu'ils sont exacts à 0,2 %.

### TOU-8 — Les samples publient avec tous les réglages AOT par défaut : 7 % de binaire de trop, et rien n'est dit du choix
- **Où** : `samples/AotOperator/AotOperator.csproj:10-20`, `samples/AotAgent/AotAgent.csproj:9-16` (`PublishAot`,
  `InvariantGlobalization`, `JsonSerializerIsReflectionEnabledByDefault`, et c'est tout)
- **Gravité** : moyenne     **Chemin** : froid (taille, démarrage), mais recopié par chaque utilisateur
- **Preuve** : mesuré, une publication `net11.0` `linux-x64` à la fois

  | Réglage | `AotOperator` | `AotAgent` |
  |---|--:|--:|
  | défaut | 18 210 688 | 12 702 136 |
  | `StackTraceSupport=false` | 16 891 664 (**−7,2 %**) | |
  | `OptimizationPreference=Size` | 17 851 840 (−2,0 %) | 12 432 120 (−2,1 %) |
  | `OptimizationPreference=Speed` | 19 231 760 (+5,6 %) | 13 455 928 (+5,9 %) |
  | `IlcInstructionSet=x86-64-v3` | 18 292 512 (+0,4 %) | |
  | code async du runtime (TOU-15) | à venir | 12 295 688 (**−3,2 %**) |

- **Coût actuel** : `EventSourceSupport` est actif (le SDK Web l'impose : `--feature:System.Diagnostics.Tracing.EventSource.IsSupported=true`
  dans le `.ilc.rsp`), les messages du framework sont embarqués (`UseSystemResourceKeys=false`).
- **Proposition** : écrire le choix dans le `.csproj` du sample, chaque ligne avec sa raison :
  ```xml
  <!-- AVX2 partout où tourne Kubernetes en x64 depuis 2015 ; Arm64 garde son défaut. -->
  <IlcInstructionSet Condition="'$(RuntimeIdentifier)' == 'linux-x64'">x86-64-v3</IlcInstructionSet>
  <OptimizationPreference>Speed</OptimizationPreference>   <!-- agent à fort débit ; ne rien mettre pour un opérateur -->
  ```
  `x86-64-v3` ne coûte que 0,4 % et ouvre à SimdJson et à `SearchValues` les chemins 256 bits sans test à l'exécution ; il fait échouer
  le démarrage sur un processeur plus ancien, à dire. `StackTraceSupport=false` est à **refuser** ici : un opérateur dont les journaux
  n'ont plus de noms de méthodes ne se dépanne plus. Le gain de temps de `Speed` et de `v3` n'est pas mesuré.

### TOU-9 — Le contrôleur d'exemple applique son ConfigMap à chaque passe, et s'en réveille
- **Où** : `samples/AotOperator/GreetingController.cs:38`, et le même code dans `docs/guide.md` (« An operator, per entity »)
- **Gravité** : moyenne     **Chemin** : chaud (par passe)
- **Preuve** : mesuré par le dépôt lui-même (`docs/performance.md`, « An operator's own write comes back ») : 3 requêtes par changement au
  lieu de 2, ~9 700 B pour une passe qui ne change rien ; ~7 changements par seconde au débit par défaut de 20 requêtes/s. Au
  démarrage : une requête par objet, même si rien n'a changé (150 objets : ~7 s d'application inutile).
- **Coût actuel** : le modèle par niveau est à garder, pas l'écriture aveugle. Un opérateur de 5 000 objets met 4 min à se remettre d'un
  redémarrage sans avoir rien à faire.
- **Proposition** : le sample a déjà la trace qu'il faut, `Owns<PartialObjectMetadata<V1ConfigMap>>()` (`Program.cs:37`). Poser sur
  l'enfant une annotation d'empreinte de l'état voulu et ne pas appliquer si l'enfant en cache la porte :
  ```csharp
  string wanted = Convert.ToHexStringLower(XxHash128Or(SHA256.HashData(Encoding.UTF8.GetBytes(data))));
  if (children.TryGet(ns, name, out var child) && child.Metadata?.Annotations?.GetValueOrDefault(HashKey) == wanted) { /* rien */ }
  else await context.Api.ApplyAsync(map, FieldManager, force: true, cancellationToken: ct);
  ```
  Limite à écrire : une modification de `data` par un tiers, qui laisse l'annotation, n'est réparée qu'à la resynchronisation, sauf à
  mettre `Owns<V1ConfigMap>()` et à comparer les données. C'est ce que fait déjà le `Copier` du guide. L'observation du roster
  (`GreetingRoster.cs:57`, un `GET` par passe, plus une liste triée de tous les noms à chaque événement du namespace) mérite le même cache.

### TOU-10 — Chaque job `test` compile la solution entière pour les deux cadres et n'en teste qu'un
- **Où** : `.github/workflows/ci.yml:178-179` (`dotnet build Evariops.Kubernetes.slnx`), matrice `net10.0`/`net11.0` ; `:239-240`
- **Gravité** : moyenne     **Chemin** : froid (CI)
- **Preuve** : mesuré par l'API de GitHub sur trois exécutions : `Build` 64 et 94 s (PR), 91 et 73 s (main), 70 et 69 s (release) ;
  `Test` 34 à 50 s. Le chemin critique d'une PR (177 s) est `tests (net11.0)` : 150 s, dont **94 de compilation**.
- **Coût actuel** : `src/` est compilé sept à huit fois par PR (deux jobs `test`, deux `aot`, `contract`, `checks`, `consume`).
- **Proposition** : compiler ce que le job exécute :
  ```yaml
  run: |
    for p in Client.Tests Tests Allocations.Tests Hosting.Tests; do
      dotnet build tests/Evariops.Kubernetes.$p -c Release -f "$FRAMEWORK"
    done
  ```
  Les samples et les autres projets restent compilés par `aot`, `contract` et `checks`. Le budget de 5 min est tenu : gain de confort.

### TOU-11 — `consume` refait en entier les paquets que `checks` vient de faire
- **Où** : `tools/packaging/consume.sh:13` (appelle `check.sh`), jobs `checks` et `consume` de `ci.yml`
- **Gravité** : basse     **Chemin** : froid (CI)
- **Preuve** : mesuré : 57 s de `pack` dans `checks`, 84 s dans `consume` dont le même `pack`
- **Proposition** : `consume.sh [feed]` qui accepte un dossier de paquets, et un seul job qui enchaîne les deux. −1 min de machine par
  PR, aucun effet sur la durée totale (les deux jobs finissent avant `tests (net11.0)`).

