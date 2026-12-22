# Lot 03 — Moteur opérateur

> *En cours de rédaction : constats écrits au fil de la lecture.*

## Constats

### OPE-1 — [BUG] Un délai de plus de 15 min 22 s fait déborder le calcul d'armement du timer : la file tourne à vide et brûle un à deux cœurs
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:454` (`Arm`)
- **Gravité** : haute     **Chemin** : chaud (le timer se réarme en boucle, sous le verrou de la file)
- **Preuve** : mesuré, sur `TimeProvider.System`, Linux.
- **Coût actuel** : `wait * TimeSpan.TicksPerSecond / _time.TimestampFrequency` multiplie avant de diviser. Sous Linux et macOS la
  fréquence est 10⁹ : `wait` est en nanosecondes, et `wait × 10⁷` dépasse `long.MaxValue` dès 922 s. Négatif, le produit tombe dans
  `Math.Max(1, …)` : le timer est armé à 100 ns, `Fire` ne trouve rien d'échu, réarme à 100 ns, et ainsi de suite.

  | Échéance la plus proche de la file | 1ᵉʳ armement | Armements en 1 s | CPU en 1 s |
  |---|---|--:|--:|
  | 5 min | 4 min 59,99 s | 1 | 5 ms |
  | 15 min | 14 min 59,99 s | 1 | 0 ms |
  | 16 min | 100 ns | 17 409 | 1 008 ms |
  | 30 min | 100 ns | 14 184 | 994 ms |
  | 40 min | 9 min 15 s (replié en positif, sans dommage) | 1 | 0 ms |
  | 1 h | 100 ns | 39 008 | 1 891 ms |
  | 24 h | 100 ns | 38 655 | 1 749 ms |

  Il suffit que l'échéance **la plus proche** soit au-delà : `Resync` à 30 min, 1 h ou 10 h (le défaut de controller-runtime), ou un
  `RequeueAfter` long (rotation de certificat) dans une file au repos. Avec les défauts (`Resync` 5 min ±20 %) rien ne se voit. Les tests
  ne peuvent pas l'attraper : `ManualTimeProvider` a une fréquence de 10⁷ (`ManualTimeProvider.cs:54`), Windows aussi.
- **Proposition** : laisser le `TimeProvider` convertir, sans produit intermédiaire (voir OPE-2 pour l'arrondi) :
  ```csharp
  long now = _time.GetTimestamp();
  TimeSpan wait = due <= now ? TimeSpan.Zero : _time.GetElapsedTime(now, due);
  ```
  Test à ajouter : une horloge manuelle de fréquence 10⁹. Aucune garantie touchée.

### OPE-2 — Chaque échéance réveille le timer trois à quatre fois de trop : le délai est tronqué à la milliseconde inférieure
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:450-455` (`Arm`), `:424-448` (`Fire`)
- **Gravité** : basse     **Chemin** : tiède (une fois par échéance : resync, backoff, requeue, report d'amortissement)
- **Preuve** : mesuré, `TimeProvider.System`, 132 échéances de 5 à 250 ms : 1,0 à 7,2 armements par échéance en moyenne selon le délai, 24 au pire.
- **Coût actuel** : `Timer.Change(TimeSpan)` compte en millisecondes entières, arrondies vers le bas. Le timer se déclenche donc jusqu'à
  1 ms avant l'échéance ; `Fire` ne trouve rien, réarme à une fraction de milliseconde, soit 0 ms, et tourne sur le pool de threads,
  sous le verrou de la file, jusqu'à l'échéance. À 25 à 50 µs de CPU par tour, 10 000 clés resynchronisées toutes les 5 min (33 échéances/s) y
  passent quelques millisecondes de CPU par seconde.
- **Proposition** : arrondir vers le haut, dans la même correction qu'OPE-1 :
  ```csharp
  _timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
  ```
  Une clé part alors au plus 1 ms après son échéance, jamais avant. Les tests qui avancent `ManualTimeProvider` de 9,999 s puis 1 ms
  passent toujours (vérifié sur le prototype d'OPE-3 avec le test de modèle du dépôt).

### OPE-3 — Réveiller un worker coûte 653 octets et 11 µs : `SemaphoreSlim` et une machine à états pour ce qui est, dans la vie normale d'un opérateur, le seul chemin
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:55` (`_available`), `:221-240` (`GetAsync`), `:308-345` (`TryTake`, `TryTakeAfterPermit`), `:402-406` (`Enqueue`)
- **Gravité** : haute     **Chemin** : chaud (un opérateur au repos ou peu chargé a ses workers garés : chaque événement passe par là)
- **Preuve** : mesuré (un producteur, un ajout à la fois, `n` workers garés, 60 000 réveils ; octets de tout le processus)

  | Workers garés | Aujourd'hui | Prototype |
  |--:|--|--|
  | 1 | 653 B, 11,1 µs de l'ajout à la fin, 19,4 µs de CPU | **0 B**, 4,4 µs, 6,8 µs |
  | 4 | 656 B, 13,4 µs, 22,8 µs | **0 B**, 4,9 µs, 8,6 µs |
  | 16 | 656 B, 10,1 µs, 20,3 µs | **0 B**, 2,5 µs, 7,0 µs |

- **Coût actuel** : `docs/performance.md` connaît le coût (« ~0.1 to 0.5 KB »), le mesure un peu bas et l'écarte : « paid once per wake, not per key ».
  Hors tempête, un réveil **est** une clé. Le budget « 0 octet par passe » ne tient donc que pour une file qui ne se vide jamais. Le sémaphore coûte aussi à
  chaud : chaque `Enqueue` et chaque `TryTake` prennent, sous `_gate`, le moniteur interne du sémaphore, et un réveil prend `_gate` trois fois
  (`TryTake`, la vérification de `Dispose` aux lignes 230-233, `TryTakeAfterPermit` qui refait la même vérification).
- **Proposition** : le verrou unique reste (OPE-4 dit pourquoi) ; le sémaphore part. Les workers garés sont des `IValueTaskSource<TKey>` recyclés, dans une pile (le dernier garé
  est le plus chaud), et `Enqueue` leur remet la clé directement :
  ```csharp
  public ValueTask<TKey> GetAsync(CancellationToken cancellationToken = default)
  {
      Waiter waiter;
      lock (_gate)
      {
          ObjectDisposedException.ThrowIf(_disposed, this);
          if (TakeLocked(out TKey key)) return new ValueTask<TKey>(key);          // ni machine à états, ni sémaphore
          if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<TKey>(cancellationToken);
          waiter = RentWaiterLocked();                                            // ManualResetValueTaskSourceCore, RunContinuationsAsynchronously
          Park(waiter);
      }
      return waiter.Wait(cancellationToken);                                      // UnsafeRegister : nœud recyclé par la source
  }
  ```
  Prototype complet (330 lignes, API identique) : `scratchpad/lot03/bq/WorkQueue2.cs`. Il passe le test de modèle du dépôt (`WorkQueueTests.RunModel`, 400 graines × 2 000 pas) et
  une épreuve concurrente à 8 workers avec attentes annulées (aucun recouvrement, aucune clé perdue). Contrainte ajoutée : le `ValueTask` se consomme une fois, ce que font tous les appelants.

### OPE-5 — Les sondes d'âge et `Scheduled` balaient toutes les clés connues sous le verrou de la file
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:504-519` (`Oldest`), `:134-148` (`Scheduled`) ; appelants : `EntityRuntime.cs:645-649` (deux jauges, à chaque collecte), `Probes.cs:61,66` (chaque `/healthz`)
- **Gravité** : moyenne     **Chemin** : tiède (collecte de métriques et sonde du kubelet), mais il arrête le chemin chaud pendant ce temps
- **Preuve** : mesuré, `OldestWaiting` + `OldestInFlight` sur une file dont toutes les clés sont **au repos**

  | Clés connues | Aujourd'hui (verrou tenu) | Prototype |
  |--:|--:|--:|
  | 1 000 | 9,7 µs | < 0,1 µs |
  | 10 000 | 108 µs | 0,1 µs |
  | 100 000 | 1 186 µs (`Scheduled` : 519 µs) | 0,1 µs |

- **Coût actuel** : O(clés connues), une déréférence d'`Entry` par clé, alors que la réponse ne concerne que les clés en attente ou en vol. À 100 000 clés chaque collecte bloque
  tous les workers et l'informer plus d'une milliseconde.
- **Proposition** : deux listes chaînées intrusives dans `Entry`, déjà ordonnées par construction : les clés sales dans l'ordre de leur ajout (`WaitingSince` ne décroît pas) et les passes dans l'ordre
  de leur départ. L'âge le plus grand est en tête : O(1) pour les passes, O(passes en vol) pour l'attente (sauter les clés sales dont la passe court encore). `Scheduled` devient le compte du tas (OPE-6).
  Coût : 32 octets de pointeurs par clé, rendus par la disparition des copies de clé dans les files et le tas : 165 B par clé au repos contre 157 B aujourd'hui (mesuré, 100 000 clés).

### OPE-6 — Une échéance remplacée reste dans le tas jusqu'à son heure : mémoire et travail proportionnels aux reports, pas aux clés
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:408-422` (`ScheduleLocked`), `:434-442` (`Fire`), `:277-290` (`Forget` laisse l'entrée du tas)
- **Gravité** : basse (bornée par durée du `Resync` × reports par seconde ; un `RequeueAfter` de 24 h la garde 24 h)     **Chemin** : tiède
- **Preuve** : mesuré (horloge manuelle) : 1 000 clés dont la passe réussit puis est reportée d'environ 1 s, pendant 5 min, avec un `Resync` de 5 min : **+12 288 KiB** contre +11 KiB pour un tas indexé.
- **Coût actuel** : `PriorityQueue<TKey, long>` ne sait pas déplacer un élément. Chaque échéance plus proche en ajoute un ; l'ancienne reste avec sa clé (deux chaînes retenues), même après `Forget`. Une clé amortie
  à une passe par seconde en laisse 300 derrière elle. Au passage, `PriorityQueue` est un tas quaternaire de tuples `(TKey, long)` de 24 octets : chaque niveau copie la clé entière.
- **Proposition** : un tas quaternaire indexé de `(long Due, Entry Entry)` (16 octets), `Entry.HeapIndex` pour déplacer ou retirer en O(log n) (60 lignes, `SiftUp`/`HeapRemove` du prototype). Une clé a alors une échéance au plus,
  comme le dit déjà `docs/runtime.md` ; `Fire` n'a plus à reconnaître les entrées périmées et `Forget` libère vraiment la clé.

### OPE-7 — Le délai de passe coûte trois réglages de timer et une inscription par passe : l'essentiel du temps moteur d'une passe inactive
- **Où** : `src/Evariops.Kubernetes/Internal/CallDeadline.cs:14-39` ; par passe : `EntityRuntime.cs:399,430`, `Reconciler.cs:342,386`
- **Gravité** : moyenne     **Chemin** : chaud (chaque passe des deux modèles)
- **Preuve** : mesuré

  | | `Start` + `Stop` aujourd'hui | Délai paresseux |
  |---|--:|--:|
  | 1 thread, isolé | 303 ns | 169 ns |
  | 1 worker | 358 ns | 180 ns |
  | 4 workers sur le même jeton | 1 531 ns | 540 ns |

  dont `ITimer.Change` 79 ns pièce, `UnsafeRegister` + `Dispose` 48 ns.
- **Coût actuel** : `Stop` appelle `TryReset` (timer à l'infini), le `Start` suivant rappelle `TryReset` (timer à l'infini, encore) puis `CancelAfter` (timer à 10 min). Trois passages par le verrou d'une `TimerQueue`, plus
  une inscription sur le jeton de la direction, **le même pour tous les workers**, retirée aussitôt. C'est ce qui se dégrade à 4 workers. Le tout pour un délai de 10 minutes qui ne sert jamais.
- **Proposition** : ne plus désarmer. `Start` écrit l'heure de départ ; le timer, armé une fois, se déplace lui-même quand il se déclenche pendant un appel plus récent ; l'inscription reste tant que l'appelant est le même :
  ```csharp
  public CancellationToken Start(CancellationToken caller)
  {
      lock (_gate)
      {
          bool renewed = _source is null || !_source.TryReset();   // plus de timer dans la source : TryReset ne coûte rien
          if (renewed) _source = new CancellationTokenSource();
          if (renewed || caller != _caller) { _registration.Dispose(); _caller = caller; _registration = caller.UnsafeRegister(s_cancel, _source); }
          _started = time.GetTimestamp();
          if (!_armed) Arm(timeout);
          return _source!.Token;
      }
  }
  public void Stop() { lock (_gate) _started = 0; }
  // Fire, sous _gate : appel fini => rien ; temps restant => Arm(reste) ; sinon la source est détachée, puis annulée hors du verrou.
  ```
  Prototype : `scratchpad/lot03/dl/Program.cs`, vérifié (annulé à l'heure dite, pas entre deux appels, par l'appelant, réutilisable après déclenchement). `LeaderElector` et les baux, qui changent de jeton à chaque appel,
  gardent le comportement d'aujourd'hui. À préserver : un `TryReset` à chaque `Start`, qui purge les inscriptions laissées par l'application sur le jeton de la passe précédente.

### OPE-8 — Un statut inchangé fait sérialiser puis analyser la ressource entière, spec comprise, pour hacher 330 octets
- **Où** : `src/Evariops.Kubernetes/Operators/StatusWriter.cs:314-330` (`HashOf`), `:340-358` (`StatusHash`), `:380-455` (`Hash`, `Mix`)
- **Gravité** : moyenne     **Chemin** : chaud (chaque passe d'un contrôleur qui publie son statut)
- **Preuve** : mesuré, `V1Deployment`, statut de 330 B identique dans les trois cas (temps pris sur une machine chargée : seuls les ratios valent)

  | Conteneurs dans le spec | JSON | `WriteAsync` inchangé | Statut seul, haché par mots de 8 octets | |
  |--:|--:|--:|--:|--:|
  | 1 | 1 739 B | 6,7 µs | 0,65 µs | 10× |
  | 3 | 3 569 B | 14,7 µs | 0,63 µs | 23× |
  | 8 | 8 Ko environ | 21,7 µs | 0,60 µs | 36× |

- **Coût actuel** : proportionnel au **spec**, qui n'entre pas dans le résultat : sérialisation (45 %), analyse (30 %), puis FNV-1a octet par octet (une multiplication dépendante de la précédente par octet : 1,6 µs pour 330 B,
  là où 8 octets par tour en demandent 0,08).
- **Proposition** : que le générateur de ressources écrive le statut seul, et sauter l'analyse quand rien n'est exclu (le cas par défaut) : les deux côtés passent par le même sérialiseur, donc des octets égaux disent un statut égal.
  ```csharp
  // IKubernetesResource<T>, écrit par le générateur ; faux par défaut : la voie actuelle reste.
  static virtual bool TryWriteStatus(T resource, IBufferWriter<byte> output) => false;

  if (_excluded.Length == 0 && _others.Length == 0 && T.TryWriteStatus(resource, scratch)) return Hash8(scratch.WrittenSpan);
  ```
  Le hash ne quitte pas le processus (`_written`) : en changer n'a pas d'effet de compatibilité. Avec `ExcludedFromHash` ou `OthersFields`, garder le parcours, sur le document du statut seul. Seul écart de sens : un membre `null` écrit
  explicitement compterait ; les modèles l'omettent (`WhenWritingNull`), et l'écart ne coûterait qu'une comparaison par `MergePatch.Diff`, pas une requête.

