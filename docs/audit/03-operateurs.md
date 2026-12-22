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

