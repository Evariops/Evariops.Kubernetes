# Lot 07 — Tests, bancs, samples, outils, CI

> Le filet est réel : 0 B est tenu et vérifié sur la file, la passe inactive, le statut inchangé, l'événement lu et distribué, et la CI
> rend son verdict en 3 minutes pour un budget de 5. Mais l'instrument ne voit que le cas favorable : requêtes synchrones, une clé, un
> abonné, un thread, JIT. Il ignore la moitié du coût d'une requête réelle, tous les verbes sauf deux, l'admission, et la contention.
> Le gain le plus large à portée de main est un réglage : l'async du runtime en .NET 11 (−14 à −22 % d'octets par requête, contrat rejoué).
> Les autres réglages (AOT, GC, analyseurs) ont été essayés et ne rapportent rien de mesurable. En CI, un tiers du
> chemin critique est de la compilation inutile.

## Constats

### TOU-1 — Les budgets par requête ne mesurent que des requêtes synchrones : la moitié du coût réel est invisible

> **Corrigé depuis** : `Measure.Awaited` mesure la requête qui attend sa réponse : c'est le thread mesuré qui la livre, donc le chiffre est stable à l'octet. Budgets par framework pour chaque verbe, le renouvellement, le statut et la requête tracée (`RequestAllocationTests`). `bench/profiles/Handlers.cs` répond toujours de façon synchrone.
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs:54-71` (refuse tout ce qui ne finit pas dans l'appel), `:78-93`
  (`Task.FromResult`) ; même angle mort dans `bench/profiles/Handlers.cs`
- **Gravité** : moyenne     **Chemin** : chaud (par requête)
- **Preuve** : mesuré, `GC.GetTotalAllocatedBytes(true)`, 10 000 appels, moindre de 3 séries, .NET 11
- **Coût actuel** : octets au-dessus du plancher du gestionnaire et de l'objet. Le plancher compte ici la lecture du corps, 528 B au
  lieu des 320 du test, d'où 1 016 et non 1 224 pour `GET` ; le total synchrone est le même (4 896 B) :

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
  `RenewAsync`. Recoupe CLI-5 (lot 01, mêmes ordres de grandeur sur `GET` et `PATCH`).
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
  (CLI-5, CLI-6) ne se voit pas, et une régression non plus.

### TOU-2 — La division entière laisse passer jusqu'à 1 999 octets par série sous un budget « 0 B »

> **Corrigé depuis** : un budget nul se vérifie sur le total de la série, à l'octet : plus de division. Les 10 000 Events agrégés restent sur une marge de 64 Ko, parce que la mesure couvre tous les threads.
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

### TOU-3 — Une vingtaine de chemins n'ont aucun budget, dont l'admission à 41 Ko par revue

> **Corrigé depuis** : ont maintenant un budget : l'admission (validation, mutation, 1 et 50 Ko), tous les verbes, le renouvellement, l'écriture d'un statut changé, le réveil d'un worker, les autres événements d'un informer, un à trois abonnés.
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

  Cause du premier : trois `new SimdJsonParser()` par revue (`src/Evariops.Kubernetes/Admission/AdmissionHandler.cs:277`), à ~13 B
  par octet lu chacun (mesuré : 10 968 B pour 787 B, 30 336 B pour 2 277 B), soit les quatre cinquièmes du total pour le
  petit pod. Un webhook mutant répond à chaque création, et rien ne surveille ce qu'il coûte. Détail et correction mesurée (65 808 →
  12 480 B) : COO-3, lot 04.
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
  page 4,23 et 4,63 B/octet pour 5. `docs/performance.md:29-30` et le commentaire `:182` donnent 1 208 / 1 216 et 1 536 / 1 544 : +8 B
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
- **Preuve** : lecture ; référence `watch-storm` : un tiers du CPU échantillonné n'est pas celui du programme (profileur 267 ms,
  threads du runtime 276 ms, sur 1,61 s). Les dix références viennent d'une machine de 32 cœurs (`summary.md`, « Bluefin x64, 32
  processors »), la comparaison nocturne tourne sur un runner GitHub de 4
- **Coût actuel** : une régression de +90 % du CPU par événement passe. Le meilleur cas du flux (toujours 64 Ko prêts) cache le coût d'un
  événement par lecture réseau, qui est le cas normal d'un cluster calme. `status-unchanged` recopie l'objet à chaque tour : cette copie
  domine ses 1,24 µs.
- **Proposition** : à côté d'evprof, compter les instructions (`perf stat -e instructions:u`, bruit sous 1 %) avec un seuil de 5 % ; une
  variante `watch-trickle`, un événement par `ReadAsync`. Le seuil en octets (10 %) peut descendre à 1 % : le commentaire `:25-26` dit
  lui-même qu'ils sont exacts à 0,2 %.

### TOU-8 — Les samples ne disent pas ce que coûtent les réglages AOT qu'ils laissent par défaut
- **Où** : `samples/AotOperator/AotOperator.csproj:10-20`, `samples/AotAgent/AotAgent.csproj:9-16` (`PublishAot`,
  `InvariantGlobalization`, `JsonSerializerIsReflectionEnabledByDefault`, et c'est tout)
- **Gravité** : basse     **Chemin** : froid (taille), recopié par chaque utilisateur
- **Preuve** : mesuré, une publication `net11.0` `linux-x64` à la fois. Temps : CPU des scénarios de `bench/profiles` publiés en AOT,
  meilleur de 5 tours alternés, rapporté au défaut

  | Réglage | `AotOperator` | `AotAgent` | `watch-storm` | `paged-list` | `status-changed` |
  |---|--:|--:|--:|--:|--:|
  | défaut | 18 210 688 | 12 702 136 | 1 | 1 | 1 |
  | `OptimizationPreference=Speed` | 19 231 760 (+5,6 %) | 13 455 928 (+5,9 %) | 0,99 | 1,00 | 0,93 |
  | `IlcInstructionSet=x86-64-v3` | 18 292 512 (+0,4 %) | | 0,97 | 0,98 | 0,91 |
  | `OptimizationPreference=Size` | 17 851 840 (−2,0 %) | 12 432 120 (−2,1 %) | | | |
  | `StackTraceSupport=false` | 16 891 664 (**−7,2 %**) | | | | |
  | async du runtime (TOU-15) | 18 017 360 (−1,1 %) | 12 295 688 (**−3,2 %**) | 0,98 | 1,03 | 0,95 |

  Machine partagée : les écarts de moins de 10 % sont du bruit (les médianes de `status-changed` vont dans l'autre sens).
- **Coût actuel** : aucun. Le défaut est le bon choix, et c'est ce qu'il faut écrire : sans la mesure, chacun la refait ou copie `Speed`.
- **Proposition** : ne rien changer aux réglages ; trois lignes de commentaire dans le `.csproj` du sample. `Speed` et `v3` ne gagnent
  rien de mesurable ici, et `v3` interdit le démarrage sur un processeur plus ancien. `StackTraceSupport=false` est à refuser : un opérateur
  dont les journaux n'ont plus de noms de méthodes ne se dépanne plus.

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
  string wanted = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
  if (children.TryGet(ns, name, out var child) && child.Metadata?.Annotations?.GetValueOrDefault(HashKey) == wanted) { /* rien */ }
  else await context.Api.ApplyAsync(map, FieldManager, force: true, cancellationToken: ct);
  ```
  `AddInformer<PartialObjectMetadata<V1ConfigMap>>()` donne `children` sans un watch de plus : le client partage l'informer d'`Owns`
  (`KubernetesApi.Informers.cs:30-45`, même clé). **Garantie perdue, à dire** : un tiers qui modifie `data` sans toucher l'annotation n'est
  plus corrigé. Pour la garder, mettre les données en cache (`Owns<V1ConfigMap>()`) et les comparer, comme le `Copier` du guide. L'observation du roster
  (`GreetingRoster.cs:57`, un `GET` par passe, plus une liste triée de tous les noms à chaque événement du namespace) mérite le même cache.

### TOU-10 — Le job critique de la CI compile la solution entière pour deux cadres et n'en teste qu'un
- **Où** : `.github/workflows/ci.yml:178-179` (`dotnet build Evariops.Kubernetes.slnx`), matrice `net10.0`/`net11.0`
- **Gravité** : moyenne     **Chemin** : froid (CI)
- **Preuve** : mesuré par l'API de GitHub : le chemin critique d'une PR (177 s) est `tests (net11.0)`, 150 s dont **94 de compilation**.
  Mesuré ici, un seul processus MSBuild : solution entière 278 s de CPU, les quatre projets que ce job teste en `net11.0` **121 s (−56 %)**.
- **Coût actuel** : `src/` est compilé sept fois par PR. (`contract` compile aussi les deux cadres, mais il les teste tous les deux.)
- **Proposition** : le job `net10.0`, qui a 40 s de marge, garde la solution entière et reste la barrière de compilation ; `net11.0` ne
  compile que ce qu'il lance, en une invocation (quatre `dotnet build` de suite coûtent 154 s de CPU, pas 121) :
  ```xml
  <!-- tests/ci.proj : dotnet msbuild -restore tests/ci.proj -p:Framework=net11.0 -->
  <Project DefaultTargets="Build">
    <ItemGroup><P Include="Evariops.Kubernetes.Client.Tests/*.csproj;Evariops.Kubernetes.Tests/*.csproj;Evariops.Kubernetes.Allocations.Tests/*.csproj;Evariops.Kubernetes.Hosting.Tests/*.csproj" /></ItemGroup>
    <Target Name="Restore"><MSBuild Projects="@(P)" Targets="Restore" /></Target>
    <Target Name="Build"><MSBuild Projects="@(P)" BuildInParallel="true" Properties="Configuration=Release;TargetFramework=$(Framework)" /></Target>
  </Project>
  ```
  Essayé dans une copie, restauration comprise, deux tours alternés : 45 et 53 s pour la solution, **21 et 24 s** pour ce projet, soit
  une cinquantaine de secondes à gagner sur les 94 de la CI (à confirmer là-bas). Le budget de 5 min est déjà tenu.

### TOU-11 — `consume` refait en entier les paquets que `checks` vient de faire
- **Où** : `tools/packaging/consume.sh:13` (appelle `check.sh`), jobs `checks` et `consume` de `ci.yml`
- **Gravité** : basse     **Chemin** : froid (CI)
- **Preuve** : mesuré : 57 s de `pack` dans `checks`, 84 s dans `consume` dont le même `pack`
- **Proposition** : `consume.sh [feed]` qui accepte un dossier de paquets, et un seul job qui enchaîne les deux. −1 min de machine par
  PR, aucun effet sur la durée totale (les deux jobs finissent avant `tests (net11.0)`).

### TOU-12 — Une dizaine de secondes de tests attendent une horloge réelle que `HurriedClock` sait déjà presser
- **Où** : `tests/Evariops.Kubernetes.Tests/Operators/OwnershipTests.cs:131`,
  `tests/Evariops.Kubernetes.Client.Tests/Watch/InformerTests.cs:318`, `tests/Evariops.Kubernetes.Contract.Tests/ContractTests.cs:27-48`
- **Gravité** : basse     **Chemin** : froid (durée des tests)
- **Preuve** : mesuré sur les binaires compilés (`Evariops.Kubernetes.Tests` : 60 s de tests cumulés en 19,6 s ; `Client.Tests` : 6,4 s)

  | Test | Durée | Cause | Remède |
  |---|--:|---|---|
  | `OwnershipTests.A_refused_watch_of_children…` | 5,24 s | reprises de l'informer sur `TimeProvider.System` | `new HurriedClock(20)` : **0,16 s**, 6 passages sur 6 |
  | `InformerTests.A_refusal_that_passes…` (deux cas) | 3,79 s | la même | la même, la classe déplacée dans `tests/Shared` (non essayé) |
  | `LeaderElectionModelTests.Never_two_leaders…` | 7,03 s | 300 graines dans un seul `[Fact]` : un cœur | quatre classes de 75 graines (non essayé) |
  | `Client.Tests` entier | 6,0 à 6,7 s | une classe, une file | `-parallelMode all` : 3,9 à 4,1 s, 325 tests sur 325, quatre fois |

- **Contrat** : une seule classe, donc une seule file : 303 cas par cadre (77 × trois versions, 72 sur le faux) l'un après l'autre, 51 à
  59 s de CI, alors que chaque cas a son namespace. `parallelMode` à `all` pour cet assembly, ou une classe par cible (lecture : un seul
  des trois serveurs est téléchargé ici).
- **À ne pas faire** : `-parallelMode all` sur `Evariops.Kubernetes.Tests` ne gagne rien (22 s contre 19 à 24).

### TOU-13 — Les règles de performance de l'analyseur sont éteintes, alors que `src/` les passe déjà toutes
- **Où** : `Directory.Build.props:10` (`AnalysisLevel=latest`, sans `AnalysisMode`)
- **Gravité** : basse     **Chemin** : froid (compilation)
- **Preuve** : mesuré, les quatre bibliothèques compilées en `net11.0` avec `AnalysisModePerformance=All` : **13 avertissements en tout**,
  aucun sur un chemin chaud.

  | Règle | Nombre | Où | Avis |
  |---|--:|---|---|
  | CA1815 (égalité des structs) | 6 | `KubernetesLog`, `WatchEvent`, `ResourceChange` | à éteindre : ces structs ne sont jamais comparées |
  | CA1849 (appel bloquant en async) | 5 | `DesiredStateCache:80`, `FileTokenSource:46`, `KubernetesApi.Exec:134`, `ExecutionEpoch:364`, `Drain:161` | froid ; `Flush(true)` n'a pas d'équivalent async |
  | CA1819 (propriété tableau) | 1 | `AdmissionReview.cs:144` | forme du protocole |
  | CA1823 (champ inutilisé) | 1 | `DrainCoordinator.cs:98`, `Serving` | la constante de l'état 0, documentaire |

  Plus une CA1859 dans le générateur (`SchemaBuilder.cs:649`, un `double` mis en boîte à la compilation).
- **Coût actuel** : aucun aujourd'hui. Rien n'empêche demain un `params object[]`, un tableau constant recréé (CA1861) ou un
  `ContainsKey` suivi de l'indexeur (CA1854) d'entrer.
- **Proposition** : `<AnalysisModePerformance>All</AnalysisModePerformance>` dans un `src/Directory.Build.props` qui importe celui de la
  racine, avec `CA1815`, `CA1819` et `CA1849` à `none` dans `.editorconfig`.
  Le reste devient une barrière gratuite, puisque `TreatWarningsAsErrors` est déjà là.

### TOU-14 — Des chiffres de documentation que plus rien ne vérifie
- **Où** : `docs/performance.md:29-30`, `:47-48`, `:52` ; `tests/Evariops.Kubernetes.Allocations.Tests/ClientAllocationTests.cs:182`
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : mesuré

  | Affirmation | Écrit | Réel |
  |---|---|---|
  | `GET`, `PATCH` au-dessus du plancher et de l'objet | 1 208 / 1 216 et 1 536 / 1 544 | 1 216 / 1 224 et 1 544 / 1 552 |
  | Binaire AOT d'un agent, .NET 10 | 11,2 Mio | 11,85 (12 425 992, `tools/aot/sizes.txt`) |
  | Binaire AOT d'un opérateur, .NET 10 / 11 | 16,7 / 17,0 Mio | 17,07 / 17,39 |
  | Suite de contrat | 61 cas | 77 (`ContractSuite.All`) |
  | Suite de contrat : 10,2 s avec un jeton, 5,4 s avec un certificat | le certificat deux fois plus rapide | un effet d'ordre : 18,0 s puis 9,7 s sur un serveur neuf, puis jeton 9,5 s et certificat 8,9 s |

- **Coût actuel** : la dernière ligne fait croire à un coût de l'authentification par jeton qui n'existe pas : `tools/aot/check.sh:37-38`
  lance toujours le jeton en premier, sur un API server qui vient de démarrer. Le script doit jouer la suite une fois avant de mesurer.
- **Proposition** : une seule source : `tools/aot/check.sh` et `EVARIOPS_ALLOCATIONS_REPORT` écrivent déjà ces nombres ; un script de
  vingt lignes les remplace entre deux repères dans `docs/performance.md`, et `git diff --exit-code` le vérifie en CI.

### TOU-15 — L'async du runtime (.NET 11) n'est demandé nulle part dans la configuration de build

> **Corrigé depuis** : `Directory.Build.targets` le demande pour `net11.0` et les seuls paquets livrés. Un appelant compilé en machine à états paie une conversion à chaque frontière : les projets de test ne le prennent pas. Requêtes : −12 à −20 % d'octets hors plancher et objets ; `Evariops.Kubernetes.dll` −15 %. Réveil d'un worker : 640 → 592 B.
- **Où** : `Directory.Build.targets` (rien), les quatre projets livrés de `src/`
- **Gravité** : moyenne     **Chemin** : chaud (par requête, par passe)
- **Preuve** : mesuré, les quatre paquets recompilés avec `<Features>runtime-async=on</Features>` pour `net11.0`, rien d'autre de changé.
  Complète CLI-6 (lot 01, `GET` et `PATCH`) : tous les verbes, le moteur, et la validation qui y manquait.

  | Au-dessus du plancher et de l'objet, requête asynchrone | aujourd'hui | async du runtime |
  |---|--:|--:|
  | `GetAsync<V1Pod>` | 2 221 B | 1 851 B (−17 %) |
  | `ApplyAsync<V1Lease>` | 2 863 B | 2 466 B (−14 %) |
  | `DeleteAsync<V1Lease>` | 1 406 B | 1 093 B (−22 %) |
  | `OptimisticUpdateAsync` | 4 498 B | 3 618 B (−20 %) |
  | `LeaderElector.RenewAsync` | 2 647 B | 2 214 B (−16 %) |
  | `StatusWriter` changé, total | 5 528 B | 5 088 B (−8 %) |
  | `Evariops.Kubernetes.dll` | 508 928 | 434 176 (**−15 %**) |

  Les 821 tests de `Client.Tests` et `Evariops.Kubernetes.Tests` passent sur ces assemblies (3 ignorés : `helm` absent). Et ce que
  CLI-6 laissait ouvert : le binaire AOT ainsi compilé rejoue le contrat contre un vrai Kubernetes 1.38.0 :
  77 cas sur 77, douze fois sur douze (jeton et certificat), comme le binaire d'aujourd'hui ; `AotOperator` passe son essai complet (webhooks, réconciliation, drain, arrêt sur SIGTERM). Avec un controller manager en
  plus, deux ou trois cas échouent, mais dans les deux versions : `kube-root-ca.crt`, que Kubernetes écrit dans chaque namespace, s'ajoute aux
  objets attendus (vérifié sur 150 namespaces : mêmes séquences d'événements, à la même fréquence). La suite n'a jamais prévu ce ConfigMap.
- **Proposition** : dans `Directory.Build.targets` (`TargetFramework` n'est pas encore connu dans `Directory.Build.props`) :
  ```xml
  <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0'">
    <Features>$(Features);runtime-async=on</Features>
  </PropertyGroup>
  ```
  Risque : `evprof`, qui tisse les machines à états, est à revalider avant de réenregistrer les références de `bench/profiles`. Et sans
  budget asynchrone (TOU-1), ni ce gain ni sa perte ne se verraient dans un test.

### TOU-16 — Deux jobs de contenus différents partagent la clé de cache des API servers
- **Où** : `.github/workflows/ci.yml:226-230` (`contract`, trois versions) et `:281-285` (`aot`, v1.38.0 seule), clé identique
- **Gravité** : basse     **Chemin** : froid (CI)
- **Preuve** : lecture ; les durées des jobs rendent la course réelle (`contract` 126 s, `aot` 129 s sur main)
- **Coût actuel** : une entrée de cache ne se réécrit pas. Si `aot` finit le premier, le cache garde une version sur trois et `contract`
  retélécharge les deux autres à chaque exécution, jusqu'au prochain changement de `versions.txt`. Coût borné : 9 s pour les trois.
- **Proposition** : `actions/cache/restore` dans `aot` ; seul `contract` écrit.

### TOU-17 — `FaultMatrix` prépare son scénario avec un client dont le délai réel est de 100 ms : un test instable sous charge
- **Où** : `tests/Evariops.Kubernetes.Tests/Resilience/FaultMatrix.cs:249` (`_api.CreateAsync`, délai posé en `:56`)
- **Gravité** : basse     **Chemin** : froid (fiabilité de la CI)
- **Preuve** : observé par le lot 04 sur le code d'origine, machine chargée : `The_entity_runtime_from_the_finalizer_to_the_cleanup(fault: Timeout)`
  échoue 3 fois sur 20 (« The answer began (201) and did not end in time »). Lecture : le seul `POST` du test est celui de la ligne 249, avant toute
  faute injectée. Aucun échec sur les passages de la suite faits ensuite, machine calme.
- **Coût actuel** : 100 ms suffisent d'ordinaire, pas quand la première requête du processus paie la compilation JIT à côté d'autres tests. La
  bibliothèque n'est pas en cause.
- **Proposition** : préparer avec un client à délai ordinaire (`_server.CreateClient()`), et garder les 100 ms pour ce qui est sous test. Même
  remède pour les autres `await _api.CreateAsync(...)` de préparation du fichier (`:204` par exemple).

## Challengé et conservé
- **`DrainTests.No_request_is_admitted_after…`** (`Pods/DrainTests.cs:134-172`, 8 s, 200 tours de quatre tâches qui tournent à vide) : le test le
  plus long, et il ralentit ses voisins (l'assembly prend 16 s sans lui, 19 à 24 s avec, 50 s sur une machine chargée). Je voulais le raccourcir ; la
  mesure l'interdit. Le bogue qu'il garde, remis dans une copie : trouvé 12 fois sur 12 tel quel, 7 sur 12 avec trois tâches, 5 sur 12
  avec deux, 5 sur 12 sans son `Task.Delay(5)`. Seule piste sans perte : ne le lancer que dans un des deux jobs.
- **GC serveur** du sample web : le SDK Web l'active (`System.GC.Server=true` dans le `.ilc.rsp`), mais avec DATAS
  (`DynamicAdaptationMode=1`). Mémoire résidente mesurée contre un vrai API server, 150 objets réconciliés au démarrage, 4 cœurs :
  41,2 Mo, contre 40,1 en GC station, 40,3 sans GC concurrent, 40,7 sans DATAS. Rien à changer à cette échelle.
- **`SkipLocalsInit`** : les sept `stackalloc` de `src/` font 27 à 64 octets ; leur mise à zéro ne se mesure pas. Ne vaut pas le code
  `unsafe` qu'il demande.
- **`StackTraceSupport=false`** (−7,2 %) : refusé pour un opérateur, voir TOU-8.
- **`TieredPGO`, `TieredCompilation`** : sans effet en AOT ; `TieredCompilation=false` dans `Allocations.Tests` rend les octets stables.
- **`IsAotCompatible`, `InvariantGlobalization`, réflexion JSON éteinte** : en place partout où il faut.
- **`DebugType` par défaut et `snupkg`** : les symboles ne sont pas dans les paquets ; `Containerfile` ne copie que le binaire, ni le
  `.dbg`, ni les `.xml` et `.pdb` (3 Mo) du dossier de publication.
- **Moindre de trois séries** (`Measure.cs:18-30`) : juste pour écarter la file de timers du runtime ; seule la division est à changer.
- **`Wait.Until`** : interrogation à 5 ms, plafond de 20 s ; coûte 2,5 ms en moyenne, sans incidence sauf dans une boucle.
- **`ManualTimeProvider`** dans la grande majorité des tests de coordination et de file : aucune attente réelle ; les 11 tests de la
  file, dont un modèle aléatoire de 200 graines, prennent 0,57 s.
- **`DisableParallelization`** pour la télémétrie et `ProcessWide` : jauges et octets du processus entier, sériels par nature.
- **Modèle de l'élection à 300 graines par PR, 10 000 la nuit** ; **chaos** à un tour par PR, 150 la nuit : bon partage des étages.
- **API servers démarrés côte à côte, une fois par assembly**, etcd sans `fsync`.
- **Attentes réelles de `FailoverTests`, `ChaosTests`, `EndToEndRun`** (baux de 2 s, 10 s et 120 s de kubelet) : ce sont les durées mesurées.
- **`net10.0` et `net11.0` testés tous les deux** : les chiffres diffèrent (8 B par requête) et les paquets livrent les deux.
- **`SourceGeneration.Tests` sur `net10.0` seul** : le générateur est en `netstandard2.0`, le deuxième cadre ne prouverait rien.
- **Couverture calculée une seule fois** (`net11.0`), donc un seul job paie l'instrumentation : 37 s contre 50 s de tests.
- **Le cache NuGet** : aucun gain visible dans les temps cités (`tests (net11.0)` : 119 s en release, sans cache, 142 et 150 s ailleurs),
  et pour cause : seul `nightly.yml` l'écrit, il n'est sur `main` que depuis le 22 décembre à 13 h 17 UTC et n'a encore jamais tourné. À
  remesurer après sa première nuit, comme la comparaison des profils.
- **CI sous le budget** : 177 s, 170 s et 196 s sur les trois dernières exécutions, pour 5 minutes promises.
- **Références evprof dans le dépôt** (1,2 Mo de `.tsv`) : hors des paquets, nécessaires à `evprof diff`.

## Couverture

`src/**/*.csproj` compris ; `tools/ModelGenerator/Program.cs`, `roots.txt` et `tools/openapi` relèvent du lot 02.

| Fichier | Lignes | Lu | Constats |
|---|--:|---|---|
| `.config/dotnet-tools.json` | 13 | oui | — |
| `.editorconfig` | 13 | oui | — |
| `.gitattributes` | 3 | oui | — |
| `.github/CODEOWNERS` | 1 | oui | — |
| `.github/release-drafter.yml` | 88 | oui | — |
| `.github/workflows/ci.yml` | 483 | oui | TOU-10, TOU-11, TOU-16 |
| `.github/workflows/nightly.yml` | 231 | oui | TOU-7 |
| `.github/workflows/pr-images.yml` | 197 | oui | — |
| `.github/workflows/pr-packages.yml` | 207 | oui | — |
| `.github/workflows/release-drafter.yml` | 38 | oui | — |
| `.gitignore` | 17 | oui | — |
| `.pre-commit-config.yaml` | 11 | oui | — |
| `Directory.Build.props` | 40 | oui | TOU-13 |
| `Directory.Build.targets` | 15 | oui | TOU-15 |
| `Directory.Packages.props` | 31 | oui | TOU-6 |
| `Evariops.Kubernetes.slnx` | 32 | oui | — |
| `LICENSE` | 21 | oui | — |
| `README.md` | 118 | oui | — |
| `SECURITY.md` | 37 | oui | — |
| `bench/profiles/Evariops.Kubernetes.Profiles.csproj` | 24 | oui | — |
| `bench/profiles/GreetingLoad.cs` | 127 | oui | TOU-7 |
| `bench/profiles/Handlers.cs` | 223 | oui | TOU-1, TOU-7 |
| `bench/profiles/Program.cs` | 239 | oui | TOU-6, TOU-7 |
| `bench/profiles/README.md` | 36 | oui | — |
| `bench/profiles/check.sh` | 68 | oui | TOU-7 |
| `bench/profiles/operator.sh` | 56 | oui | TOU-7 |
| `bench/profiles/packages.lock.json` | 132 | survolé (généré) | — |
| `bench/profiles/reference/events-deduplicated/alloc-types.tsv` | 287 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/gc.tsv` | 1 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/hops.tsv` | 8 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/methods.tsv` | 64 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/places.tsv` | 92 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/run.json` | 204 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/summary.md` | 180 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/threadpool-delays.tsv` | 27 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/threads.tsv` | 16 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-deduplicated/timeline.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/alloc-types.tsv` | 377 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/gc.tsv` | 10 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/hops.tsv` | 6 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/methods.tsv` | 56 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/places.tsv` | 80 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/run.json` | 202 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/summary.md` | 197 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/threadpool-delays.tsv` | 18 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/threads.tsv` | 18 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/events-distinct/timeline.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/alloc-types.tsv` | 238 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/gc.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/hops.tsv` | 9 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/methods.tsv` | 23 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/places.tsv` | 37 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/run.json` | 203 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/summary.md` | 159 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/threadpool-delays.tsv` | 65 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/threads.tsv` | 19 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/idle-passes/timeline.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/alloc-types.tsv` | 246 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/gc.tsv` | 37 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/methods.tsv` | 26 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/places.tsv` | 68 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/run.json` | 203 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/summary.md` | 172 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/threadpool-delays.tsv` | 56 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/threads.tsv` | 15 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/lease-renewals/timeline.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/alloc-types.tsv` | 284 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/gc.tsv` | 20 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/hops.tsv` | 62 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/methods.tsv` | 233 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/places.tsv` | 643 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/profiler-events.tsv` | 10 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/run.json` | 228 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/summary.md` | 200 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/threadpool-delays.tsv` | 63 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/threads.tsv` | 33 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-create/timeline.tsv` | 81 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/alloc-types.tsv` | 173 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/gc.tsv` | 8 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/hops.tsv` | 50 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/methods.tsv` | 234 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/places.tsv` | 668 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/profiler-events.tsv` | 10 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/run.json` | 228 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/summary.md` | 200 | en-tête et tableaux de tête | TOU-7 |
| `bench/profiles/reference/operator-update/threadpool-delays.tsv` | 64 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/threads.tsv` | 31 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/operator-update/timeline.tsv` | 81 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/alloc-types.tsv` | 258 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/gc.tsv` | 92 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/methods.tsv` | 37 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/places.tsv` | 153 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/run.json` | 202 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/summary.md` | 200 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/threadpool-delays.tsv` | 65 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/threads.tsv` | 16 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/paged-list/timeline.tsv` | 4 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/alloc-types.tsv` | 251 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/gc.tsv` | 27 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/methods.tsv` | 23 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/places.tsv` | 105 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/run.json` | 203 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/summary.md` | 176 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/threadpool-delays.tsv` | 65 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/threads.tsv` | 15 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-changed/timeline.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/alloc-types.tsv` | 164 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/gc.tsv` | 17 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/methods.tsv` | 6 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/places.tsv` | 13 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/run.json` | 202 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/summary.md` | 104 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/threadpool-delays.tsv` | 63 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/threads.tsv` | 14 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/status-unchanged/timeline.tsv` | 3 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/alloc-types.tsv` | 310 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/gc.tsv` | 67 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/hops.tsv` | 9 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/methods.tsv` | 62 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/places.tsv` | 116 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/profiler-events.tsv` | 2 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/run.json` | 203 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/summary.md` | 187 | en-tête et tableaux de tête | TOU-7 |
| `bench/profiles/reference/watch-storm/threadpool-delays.tsv` | 65 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/threads.tsv` | 17 | survolé (généré) | TOU-7 |
| `bench/profiles/reference/watch-storm/timeline.tsv` | 4 | survolé (généré) | TOU-7 |
| `docs/analyzers.md` | 67 | oui | — |
| `docs/boundary.md` | 71 | oui | — |
| `docs/design.md` | 188 | oui | — |
| `docs/guide.md` | 351 | oui | TOU-9 |
| `docs/migration.md` | 135 | oui | — |
| `docs/performance.md` | 107 | oui | TOU-9, TOU-14 |
| `docs/runtime.md` | 211 | oui | — |
| `docs/testing.md` | 168 | oui | — |
| `global.json` | 10 | oui | — |
| `local-feed/README.md` | 4 | oui | — |
| `nuget.config` | 35 | oui | — |
| `renovate.json` | 86 | oui | — |
| `samples/AotAgent/AotAgent.csproj` | 24 | oui | TOU-8 |
| `samples/AotAgent/OperatorSmoke.cs` | 259 | oui | — |
| `samples/AotAgent/Program.cs` | 59 | oui | — |
| `samples/AotAgent/packages.lock.json` | 146 | survolé (généré) | — |
| `samples/AotOperator/AotOperator.csproj` | 30 | oui | TOU-8 |
| `samples/AotOperator/Containerfile` | 12 | oui | — |
| `samples/AotOperator/Greeting.cs` | 45 | oui | — |
| `samples/AotOperator/GreetingController.cs` | 66 | oui | TOU-9 |
| `samples/AotOperator/GreetingRoster.cs` | 80 | oui | TOU-9 |
| `samples/AotOperator/Program.cs` | 71 | oui | TOU-9 |
| `samples/AotOperator/packages.lock.json` | 144 | survolé (généré) | — |
| `src/Evariops.Kubernetes.Client.SourceGeneration/Evariops.Kubernetes.Client.SourceGeneration.csproj` | 29 | oui | — |
| `src/Evariops.Kubernetes.Client/Evariops.Kubernetes.Client.csproj` | 56 | oui | — |
| `src/Evariops.Kubernetes.Hosting/Evariops.Kubernetes.Hosting.csproj` | 39 | oui | — |
| `src/Evariops.Kubernetes.SourceGeneration/Evariops.Kubernetes.SourceGeneration.csproj` | 29 | oui | — |
| `src/Evariops.Kubernetes.Testing/Evariops.Kubernetes.Testing.csproj` | 42 | oui | — |
| `src/Evariops.Kubernetes/Evariops.Kubernetes.csproj` | 56 | oui | — |
| `tests/.editorconfig` | 5 | oui | — |
| `tests/Evariops.Kubernetes.Allocations.Tests/ClientAllocationTests.cs` | 197 | oui | TOU-3, TOU-4, TOU-5 |
| `tests/Evariops.Kubernetes.Allocations.Tests/CoordinationAllocationTests.cs` | 39 | oui | TOU-1 |
| `tests/Evariops.Kubernetes.Allocations.Tests/Evariops.Kubernetes.Allocations.Tests.csproj` | 30 | oui | TOU-1 |
| `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs` | 151 | oui | TOU-1, TOU-2 |
| `tests/Evariops.Kubernetes.Allocations.Tests/OperatorAllocationTests.cs` | 214 | oui | TOU-2, TOU-3 |
| `tests/Evariops.Kubernetes.Allocations.Tests/WatchAllocationTests.cs` | 94 | oui | TOU-2, TOU-3, TOU-4 |
| `tests/Evariops.Kubernetes.Allocations.Tests/packages.lock.json` | 312 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Candidate/Evariops.Kubernetes.Candidate.csproj` | 15 | oui | — |
| `tests/Evariops.Kubernetes.Candidate/Program.cs` | 68 | oui | — |
| `tests/Evariops.Kubernetes.Candidate/packages.lock.json` | 56 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Client.Tests/Connection/ImpersonationTests.cs` | 108 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Connection/InPodTests.cs` | 130 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Connection/KubeconfigTests.cs` | 308 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Connection/Pki.cs` | 79 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Connection/ServerCertificateTests.cs` | 173 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Connection/TokenSourceTests.cs` | 211 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Diagnostics/TelemetryTests.cs` | 206 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Evariops.Kubernetes.Client.Tests.csproj` | 30 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Json.Errors.cs` | 43 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Json.cs` | 22 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Models/CustomResourceTests.cs` | 73 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Models/GeneratedModelTests.cs` | 100 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Models/SpecialTypeTests.cs` | 131 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Patches/JsonPointerTests.cs` | 46 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Patches/MergePatchTests.cs` | 108 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Patches/StoredListTests.cs` | 78 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Testing/TestingHelperTests.cs` | 140 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Verbs/ExecTests.cs` | 237 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Verbs/OptimisticTests.cs` | 154 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Verbs/RequestPathTests.cs` | 73 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Verbs/TransportTests.cs` | 250 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Verbs/VerbTests.cs` | 265 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Watch/DesiredStateCacheTests.cs` | 97 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Watch/InformerTests.cs` | 757 | oui | TOU-12 |
| `tests/Evariops.Kubernetes.Client.Tests/Watch/ProjectionTests.cs` | 62 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Watch/WatchTests.cs` | 174 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/Yaml/YamlReaderTests.cs` | 170 | oui | — |
| `tests/Evariops.Kubernetes.Client.Tests/packages.lock.json` | 366 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Contract.Tests/ApiServers.cs` | 172 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/BoundaryTests.cs` | 210 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/ChaosTests.cs` | 355 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/ClusterHelperTests.cs` | 69 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/ConnectionTests.cs` | 88 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/ContractTests.cs` | 61 | oui | TOU-12 |
| `tests/Evariops.Kubernetes.Contract.Tests/Evariops.Kubernetes.Contract.Tests.csproj` | 36 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/FailoverTests.cs` | 163 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/FakeFidelityTests.cs` | 615 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/WebhookTests.cs` | 147 | oui | — |
| `tests/Evariops.Kubernetes.Contract.Tests/packages.lock.json` | 350 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Contract/Boundary.cs` | 37 | oui | — |
| `tests/Evariops.Kubernetes.Contract/ContractCase.cs` | 81 | oui | — |
| `tests/Evariops.Kubernetes.Contract/ContractSuite.Apply.cs` | 255 | oui | — |
| `tests/Evariops.Kubernetes.Contract/ContractSuite.Certificates.cs` | 38 | oui | — |
| `tests/Evariops.Kubernetes.Contract/ContractSuite.Coordination.cs` | 315 | oui | — |
| `tests/Evariops.Kubernetes.Contract/ContractSuite.Operators.cs` | 519 | oui | — |
| `tests/Evariops.Kubernetes.Contract/ContractSuite.cs` | 799 | oui | TOU-14 |
| `tests/Evariops.Kubernetes.Contract/Evariops.Kubernetes.Contract.csproj` | 23 | oui | — |
| `tests/Evariops.Kubernetes.Contract/Sprocket.cs` | 147 | oui | — |
| `tests/Evariops.Kubernetes.Contract/WatchProbe.cs` | 81 | oui | — |
| `tests/Evariops.Kubernetes.Contract/Widget.cs` | 132 | oui | — |
| `tests/Evariops.Kubernetes.Contract/packages.lock.json` | 56 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.EndToEnd/AdmissionProber.cs` | 109 | oui | — |
| `tests/Evariops.Kubernetes.EndToEnd/EndToEndRun.cs` | 537 | oui | — |
| `tests/Evariops.Kubernetes.EndToEnd/Evariops.Kubernetes.EndToEnd.csproj` | 21 | oui | — |
| `tests/Evariops.Kubernetes.EndToEnd/Greeting.cs` | 36 | oui | — |
| `tests/Evariops.Kubernetes.EndToEnd/Program.cs` | 40 | oui | — |
| `tests/Evariops.Kubernetes.EndToEnd/packages.lock.json` | 24 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Endurance/Evariops.Kubernetes.Endurance.csproj` | 17 | oui | — |
| `tests/Evariops.Kubernetes.Endurance/Program.cs` | 111 | oui | — |
| `tests/Evariops.Kubernetes.Endurance/packages.lock.json` | 31 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/DrainTests.cs` | 156 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/Evariops.Kubernetes.Hosting.Tests.csproj` | 35 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/ImpersonationTests.cs` | 87 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/LogScopeTests.cs` | 113 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/OperatorHostTests.cs` | 513 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/ReconcilerHostTests.cs` | 142 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/Thing.cs` | 30 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/WebhookTests.cs` | 264 | oui | — |
| `tests/Evariops.Kubernetes.Hosting.Tests/packages.lock.json` | 336 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/CrdGeneratorTests.cs` | 554 | oui | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/Evariops.Kubernetes.SourceGeneration.Tests.csproj` | 29 | oui | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/GeneratorHarness.cs` | 94 | oui | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/GeneratorTests.cs` | 184 | oui | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/OperatorAnalyzerTests.cs` | 338 | oui | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/UsageAnalyzerTests.cs` | 225 | oui | — |
| `tests/Evariops.Kubernetes.SourceGeneration.Tests/packages.lock.json` | 186 | survolé (généré) | — |
| `tests/Evariops.Kubernetes.Tests/Admission/AdmissionTests.cs` | 179 | oui | — |
| `tests/Evariops.Kubernetes.Tests/CapturedLog.cs` | 16 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Certificates/CertificateSigningTests.cs` | 274 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Certificates/CertificatesTests.cs` | 340 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/CasRegisterTests.cs` | 413 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/ExecutionEpochTests.cs` | 297 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/LeaderElectionModelTests.cs` | 219 | oui | TOU-12 |
| `tests/Evariops.Kubernetes.Tests/Coordination/LeaderElectorTests.cs` | 562 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/LeaderGatedServiceTests.cs` | 133 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/LeadershipTermTests.cs` | 154 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/LeaseHeartbeatMonitorTests.cs` | 168 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Coordination/LeaseManagerTests.cs` | 169 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Evariops.Kubernetes.Tests.csproj` | 35 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Manifests/DriftTests.cs` | 171 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Manifests/OperatorManifestTests.cs` | 279 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Manifests/RbacTests.cs` | 159 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Manifests/YamlTests.cs` | 175 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/CrdInstallerTests.cs` | 176 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/EdgeSourceTests.cs` | 240 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/EmptiedObjectsTests.cs` | 55 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/EntityRuntimeTests.cs` | 394 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/EventRecorderTests.cs` | 277 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/FailpointTests.cs` | 97 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/FinalizersTests.cs` | 100 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/FutileActionBreakerTests.cs` | 313 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/Gadget.cs` | 80 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/OwnershipTests.cs` | 265 | oui | TOU-12 |
| `tests/Evariops.Kubernetes.Tests/Operators/ProbeTests.cs` | 267 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/ReconcilerTests.cs` | 531 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/SecretReaderTests.cs` | 70 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/StatusWriterTests.cs` | 298 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Operators/WorkQueueTests.cs` | 443 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Pods/DaemonSetTests.cs` | 106 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Pods/DrainTests.cs` | 174 | oui | gardé |
| `tests/Evariops.Kubernetes.Tests/Pods/PodsTests.cs` | 347 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Resilience/FaultMatrix.cs` | 356 | oui | TOU-17 |
| `tests/Evariops.Kubernetes.Tests/Resilience/HurriedClock.cs` | 31 | oui | TOU-12 |
| `tests/Evariops.Kubernetes.Tests/Testing/BoundaryAuditTests.cs` | 89 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Testing/ClusterHelperTests.cs` | 151 | oui | — |
| `tests/Evariops.Kubernetes.Tests/Testing/FakeApiServerTests.cs` | 122 | oui | — |
| `tests/Evariops.Kubernetes.Tests/packages.lock.json` | 366 | survolé (généré) | — |
| `tests/Packaging/Consumer/Consumer.csproj` | 18 | oui | — |
| `tests/Packaging/Consumer/Program.cs` | 35 | oui | — |
| `tests/Shared/Wait.cs` | 38 | oui | — |
| `tools/ModelGenerator/ModelGenerator.csproj` | 10 | oui | — |
| `tools/ModelGenerator/packages.lock.json` | 5 | survolé (généré) | — |
| `tools/aot/check.sh` | 67 | oui | TOU-14 |
| `tools/aot/sizes.txt` | 9 | oui | TOU-14 |
| `tools/apiserver/README.md` | 31 | oui | — |
| `tools/apiserver/fetch.sh` | 61 | oui | — |
| `tools/apiserver/pin.sh` | 30 | oui | — |
| `tools/apiserver/restart-apiserver.sh` | 35 | oui | — |
| `tools/apiserver/start.sh` | 183 | oui | — |
| `tools/apiserver/stop.sh` | 22 | oui | — |
| `tools/apiserver/versions.txt` | 16 | oui | — |
| `tools/ci/durations.sh` | 45 | oui | — |
| `tools/coverage/check.sh` | 23 | oui | — |
| `tools/coverage/settings.xml` | 13 | oui | — |
| `tools/coverage/summary.py` | 55 | oui | — |
| `tools/e2e/run.sh` | 36 | oui | — |
| `tools/evprof/pack-local.sh` | 57 | oui | — |
| `tools/kind/README.md` | 17 | oui | — |
| `tools/kind/fetch.sh` | 25 | oui | — |
| `tools/kind/start.sh` | 30 | oui | — |
| `tools/kind/stop.sh` | 15 | oui | — |
| `tools/kind/versions.txt` | 5 | oui | — |
| `tools/packaging/check.sh` | 60 | oui | TOU-11 |
| `tools/packaging/consume.sh` | 42 | oui | TOU-11 |
| `tools/publicapi/update.sh` | 27 | oui | — |
| `tools/simdjson/pack-local.sh` | 27 | oui | — |
