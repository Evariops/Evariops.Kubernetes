# Lot 03 — Moteur opérateur

> Le moteur est sain : les passes qui n'attendent pas n'allouent rien, et une file à verrou unique suffit (2 millions de passes vides par seconde, mille fois plus que le débit d'un serveur d'API).
> Le plus grave n'est pas une lenteur mais un débordement : un délai de plus de 15 min 22 s fait tourner la file à vide et brûle un cœur ou plus, sous Linux (OPE-1). Quelques lignes à corriger, vérifiées.
> Ensuite viennent les coûts que les budgets du dépôt ne voient pas, parce que ses tests mesurent une file qui ne se vide jamais et des passes qui n'attendent jamais : le réveil d'un worker (653 B, 11 µs : OPE-3)
> et les machines à états d'une passe réelle (248 à 528 B : OPE-15). Les deux tombent à 0 B dans les prototypes. Puis le statut, qui paie le spec (OPE-8, OPE-9), et trois quadratiques étroits (OPE-11, OPE-12, OPE-19).
> Quatre bugs : OPE-1, OPE-10, OPE-22, OPE-23. Mesures prises sur quatre cœurs partagés et chargés : lire les rapports, pas les valeurs absolues. Le prototype de la file est dans `prototypes/`.

## Constats

### OPE-1 — [BUG] Un délai de plus de 15 min 22 s fait déborder le calcul d'armement du timer : la file tourne à vide et brûle jusqu'à deux cœurs et demi

> **Corrigé depuis** : la durée est convertie par l'horloge (`GetElapsedTime`). L'arrondi à la milliseconde d'OPE-2 n'est pas compris. Test : `A_far_deadline_arms_the_timer_once_on_a_clock_that_counts_nanoseconds`.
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
  | 40 min | 9 min 15 s (replié en positif) | 1 | 0 ms |
  | 1 h | 100 ns | 39 008 | 1 891 ms |
  | 24 h | 100 ns | 38 655 | 1 749 ms |

  Le produit change de signe tous les 922 s : à mesure qu'une échéance lointaine approche, la file brûle un cœur pendant 15 min 22 s, dort
  15 min 22 s, et recommence. Il suffit que l'échéance **la plus proche** soit au-delà : `Resync` à 15 min (±20 %), 30 min, 1 h ou 10 h (le défaut de
  controller-runtime), ou un `RequeueAfter` long (rotation de certificat) dans une file au repos. Reproduit de bout en bout : un `EntityRuntime`, une seule ressource,
  rien à faire, `Resync` à 60 min : **78 % d'un cœur** ; à 5 min : 0,0 %. Avec les défauts (5 min ±20 %) rien ne se voit. Les tests ne l'attrapent
  pas : `ManualTimeProvider` a une fréquence de 10⁷ (`ManualTimeProvider.cs:54`), Windows aussi ; et `A_deadline_that_replaces_another_allocates_nothing` (23 h, horloge du système) tombe dedans sans le voir.
- **Proposition**, compilée et testée avec OPE-2 : laisser le `TimeProvider` convertir, sans produit intermédiaire.
  ```csharp
  private void Arm(long due)
  {
      _armedAt = due;
      long now = _time.GetTimestamp();
      TimeSpan wait = due <= now ? TimeSpan.Zero : _time.GetElapsedTime(now, due);
      if (ReferenceEquals(_time, TimeProvider.System))
      {
          wait = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));   // OPE-2 : son timer compte en ms entières, arrondies vers le bas
      }
      _timer.Change(wait, Timeout.InfiniteTimeSpan);
  }
  ```
  Contre-vérifié hors du lot, sur une machine moins chargée : une seule clé à 16 min, 1 h ou 10 h coûte **2,3 à 2,4 cœurs** avant, 0,0 % après.
  `Evariops.Kubernetes.Tests` : 493 réussis, 0 échec, 3 ignorés (helm absent). Aucun plafond à ajouter : `AddAfter` borne déjà tout délai à 24 h
  (`MaxDelay`), loin des 49,7 jours que `Timer` refuse. Test à ajouter : une horloge manuelle de fréquence 10⁹. Aucune garantie touchée.

### OPE-2 — Chaque échéance réveille le timer trois à quatre fois de trop : le délai est tronqué à la milliseconde inférieure
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:450-455` (`Arm`), `:424-448` (`Fire`)
- **Gravité** : basse     **Chemin** : tiède (une fois par échéance : resync, backoff, requeue, report d'amortissement)
- **Preuve** : mesuré, `TimeProvider.System`, 172 échéances de 5 à 250 ms : 1,0 à 7,2 armements par échéance en moyenne selon le délai, 24 au pire.
- **Coût actuel** : `Timer.Change(TimeSpan)` compte en millisecondes entières, arrondies vers le bas. Le timer se déclenche donc jusqu'à
  1 ms avant l'échéance ; `Fire` ne trouve rien, réarme à une fraction de milliseconde, soit 0 ms, et tourne sur le pool de threads,
  sous le verrou de la file, jusqu'à l'échéance. À 25 à 50 µs de CPU par tour, 10 000 clés resynchronisées toutes les 5 min (33 échéances/s) y
  passent quelques millisecondes de CPU par seconde.
- **Proposition** : arrondir vers le haut, **pour `TimeProvider.System` seulement** : le code est dans OPE-1. Une clé part alors au plus 1 ms
  après son échéance, jamais avant. Arrondir pour toute horloge serait une erreur : une horloge manuelle avance à la fraction de milliseconde, et
  `WorkQueueTests.The_backoff_doubles_with_equal_jitter_and_resets_on_success` échoue alors (vérifié), la clé n'étant pas prête à l'heure exacte.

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
- **Proposition** : le verrou unique reste (voir « Challengé et conservé ») ; le sémaphore part. Les workers garés sont des `IValueTaskSource<TKey>` recyclés, dans une pile (le dernier garé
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
  Prototype complet, API identique : [`prototypes/ope-3-5-6-work-queue.patch`](prototypes/ope-3-5-6-work-queue.patch). Substitué à la
  file du dépôt, il passe toute la suite `Evariops.Kubernetes.Tests` (493 réussis, 0 échec, 3 ignorés). Il passe aussi le test de modèle du dépôt (`WorkQueueTests.RunModel`, 400 graines × 2 000 pas) et
  une épreuve concurrente à 8 workers avec attentes annulées (aucun recouvrement, aucune clé perdue). Contrainte ajoutée : le `ValueTask` se consomme une fois, ce que font tous les appelants.

### OPE-4 — Des échéances qui tombent ensemble sont versées sous une seule prise du verrou : 5,6 ms pour 10 000 clés, 105 ms pour 100 000
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:424-448` (`Fire`)
- **Gravité** : basse (l'étalement de ±20 % du `Resync` évite le cas ordinaire ; reste une machine suspendue puis reprise, ou des `RequeueAfter` égaux après une panne)     **Chemin** : tiède
- **Preuve** : mesuré, durée pendant laquelle ni un worker ni l'informer ne passe :

  | Échéances dues | Aujourd'hui | Prototype (tas indexé, sans sémaphore) |
  |--:|--:|--:|
  | 1 000 | 0,34 ms | 0,18 ms |
  | 10 000 | 5,59 ms | 1,82 ms |
  | 100 000 | 105 ms | 44 ms |

- **Proposition** : verser par lots de 256, puis `Arm(now)` et rendre le verrou : les workers prennent les premières clés pendant que le timer verse les suivantes. Trois lignes, aucune garantie touchée (l'ordre des échéances est conservé).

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
  Prototype vérifié (annulé à l'heure dite, pas entre deux appels, par l'appelant, réutilisable après déclenchement). `LeaderElector` et les baux, qui changent de jeton à chaque appel,
  gardent le comportement d'aujourd'hui. À préserver : un `TryReset` à chaque `Start`, qui purge les inscriptions laissées par l'application sur le jeton de la passe précédente.

### OPE-8 — Un statut inchangé fait sérialiser puis analyser la ressource entière, spec comprise, pour hacher 330 octets
- **Où** : `src/Evariops.Kubernetes/Operators/StatusWriter.cs:314-330` (`HashOf`), `:340-358` (`StatusHash`), `:380-455` (`Hash`, `Mix`)
- **Gravité** : moyenne     **Chemin** : chaud (chaque passe d'un contrôleur qui publie son statut)
- **Preuve** : mesuré, `V1Deployment`, statut de 330 B identique dans les trois cas (meilleur de cinq exécutions pour 1 et 3 conteneurs, de deux pour 8, sur une machine partagée : lire les ratios)

  | Conteneurs dans le spec | JSON | `WriteAsync` inchangé | Statut seul, haché par mots de 8 octets | |
  |--:|--:|--:|--:|--:|
  | 1 | 1 739 B | 4,7 µs | 0,41 µs | 11× |
  | 3 | 3 569 B | 7,9 µs | 0,43 µs | 19× |
  | 8 | 8 144 B | 16,3 µs | 0,40 µs | 41× |

- **Coût actuel** : proportionnel au **spec**, qui n'entre pas dans le résultat : sérialisation (2,2 µs pour un conteneur), analyse (1,2 µs), puis FNV-1a octet par octet (une multiplication dépendante de la précédente par octet : environ 0,9 µs pour 330 B,
  par différence, là où 8 octets par tour en demandent 0,08).
- **Proposition** : que le générateur de ressources écrive le statut seul, et sauter l'analyse quand rien n'est exclu (le cas par défaut) : les deux côtés passent par le même sérialiseur, donc des octets égaux disent un statut égal.
  ```csharp
  // IKubernetesResource<T>, écrit par le générateur ; faux par défaut : la voie actuelle reste.
  static virtual bool TryWriteStatus(T resource, IBufferWriter<byte> output) => false;

  if (_excluded.Length == 0 && _others.Length == 0 && T.TryWriteStatus(resource, scratch)) return Hash8(scratch.WrittenSpan);
  ```
  Le hash ne quitte pas le processus (`_written`) : en changer n'a pas d'effet de compatibilité. Avec `ExcludedFromHash` ou `OthersFields`, garder le parcours, sur le document du statut seul. Seul écart de sens : un membre `null` écrit
  explicitement compterait ; les modèles l'omettent (`WhenWritingNull`), et l'écart ne coûterait qu'une comparaison par `MergePatch.Diff`, pas une requête.

### OPE-9 — Un statut qui change fait sérialiser la ressource cinq fois et l'analyser cinq fois avant et après sa requête
- **Où** : `src/Evariops.Kubernetes/Operators/StatusWriter.cs:138` (`HashOf(modified)`), `:170` (`HashOf(current)`), `:178-179` (`modified`, encore), `:190-192` (`current`, encore, puis `MergePatch.Diff` qui analyse les deux), `:200` (`HashOf(written)`)
- **Gravité** : moyenne     **Chemin** : chaud (chaque statut écrit)
- **Preuve** : lecture (le compte) ; mesuré, travail de codec d'un statut changé, requête exclue (meilleur de cinq exécutions pour 1 et 3 conteneurs, de deux pour 8 ; une exécution isolée peut s'inverser sous la charge)

  | Conteneurs | Aujourd'hui : 5 sérialisations, 5 analyses | Tampons gardés : 3 et 4 | |
  |--:|--:|--:|--:|
  | 1 | 22,9 µs | 16,5 µs | −28 % |
  | 3 | 40,1 µs | 26,5 µs | −34 % |
  | 8 | 83,7 µs | 54,3 µs | −35 % |

- **Coût actuel** : `HashOf` jette le tampon que la suite reconstruit à l'identique. En mode fusion sans membre exclu, `HashOf(current) == hash` refait en outre ce que `MergePatch.Diff` conclut lui-même (il rend `null`, et les lignes 193-197 traitent ce cas).
- **Proposition** : sérialiser `modified` une fois dans `after` (le hacher depuis ce tampon), `current` une fois dans `before`, et ne hacher `current` que si `_excluded` n'est pas vide ou en apply. Avec OPE-8 il ne reste que des documents de statut :
  le coût ne dépend plus du spec. Garantie intacte : le 409 relit et recompare comme aujourd'hui.

### OPE-10 — [BUG] `StatusWriter` garde pour toujours ce qu'il a écrit de chaque ressource : personne n'appelle `Forget`

> **Corrigé depuis** : un `EntityRuntime<T>` prévient, à la suppression, les `StatusWriter<T>` créés sur le même client ; ils sont tenus par des références faibles, sans changement d'API publique. Un `StatusWriter` sur un autre client, ou utilisé avec un `Reconciler`, reste à prévenir par l'application : la documentation de `Forget` le dit. Test : `A_status_writer_forgets_a_deleted_resource_and_keeps_the_others`.
- **Où** : `src/Evariops.Kubernetes/Operators/StatusWriter.cs:92` (`_written`), `:217-219` : « Forgets what was written for a resource that is gone; **the runtime calls it at deletion** »
- **Gravité** : moyenne     **Chemin** : tiède (croissance lente et sans borne)
- **Preuve** : lecture (`grep` : aucun appel hors d'un test ; `EntityRuntime` ne connaît pas `StatusWriter` ; ni `samples/AotOperator/GreetingController.cs` ni `docs/guide.md:156` ne l'appellent dans `DeletedAsync`) et mesure : **253 B** par ressource écrite.
- **Coût actuel** : 1 000 ressources créées et supprimées par jour font 90 Mo par an, peu ; un opérateur de tâches éphémères (10 par seconde) prend 220 Mo par jour.
- **Proposition** : que le runtime tienne la promesse. Le plus simple sans lier les deux types : `ReconcileContext.StatusWriter<T>()` fourni par le runtime, ou `EntityRuntime.OnForgotten(Action<ResourceKey>)` appelé à côté de `Queue.Forget(key)`
  (`EntityRuntime.cs:482`). À défaut, corriger le commentaire, l'exemple et le guide : `DeletedAsync` appelle `_status.Forget(context.Key)`.

### OPE-11 — `EmptiedObjects` est quadratique en temps et en mémoire dans la taille des tableaux du statut

> **Corrigé depuis** : un arbre de formes, construit en une lecture. 400 éléments : 17,9 → 0,29 ms et 33,4 Mo → 1 472 B ; un seul élément passe de 1,5 à 2,0 µs. 60 000 documents tirés au hasard donnent la même sortie que l'ancien code.
- **Où** : `src/Evariops.Kubernetes/Operators/EmptiedObjects.cs:79-122` (`Write`), `:172-199` (`Members`, `Items`), `:69` (un `SimdJsonParser` neuf par appel)
- **Gravité** : moyenne (cas étroit, mais il explose)     **Chemin** : tiède (écriture d'un statut par apply, dès qu'il contient **un** objet vide, où que ce soit)
- **Preuve** : mesuré : un statut avec une map vidée et un tableau de `n` éléments de cinq membres

  | `n` | Aujourd'hui | Prototype |
  |--:|--:|--:|
  | 1 | 1,5 µs, 3 328 B | 2,8 µs, 1 248 B |
  | 10 | 60 µs, 37 352 B | 6,6 µs, 1 248 B |
  | 100 | 2,0 ms, 2 184 184 B | 75 µs, 1 248 B |
  | 400 | **34,9 ms, 33 406 120 B** | 304 µs, 1 248 B |

- **Coût actuel** : pour chaque membre de chaque élément, `Members(items, nom)` reparcourt **tous** les éléments stockés et remplit une nouvelle liste ; le résultat est pourtant le même pour tous les éléments d'un tableau. Les listes de 100 éléments
  et plus finissent en grand nombre dans la génération 0, celles de quelques milliers dans le LOH.
- **Proposition** : fusionner une fois ce qui est stocké en un arbre de formes (`HasMembers`, membres par nom, forme commune des éléments), puis écrire en le descendant :
  ```csharp
  internal sealed class Shape { public bool HasMembers; public Shape? Items; public Shape? Member(ReadOnlySpan<byte> name); public void Merge(SimdJsonElement value); }
  ```
  Prototype essayé : **Sortie identique octet pour octet** sur 60 000 paires de documents aléatoires, `others` compris. Le parseur vient d'un emplacement de thread, comme les autres.

### OPE-12 — Un objet qui réveille `n` clés coûte n² comparaisons à chacun de ses changements

> **Corrigé depuis** : chaque clé est d'abord comparée à celle de la même place, puis cherchée, par un `HashSet` au-delà de 16. Dans un informer réel, clés inchangées : 1 000 clés 2 156 → 7 µs, 100 clés 26 → 1,3 µs, 10 clés 0,70 → 0,20 µs, mêmes réveils. Tests : `EdgeSourceTests`.
- **Où** : `src/Evariops.Kubernetes/Operators/EdgeSources.cs:76-83` (`keys.IndexOf(keys[i], 0, before)`)
- **Gravité** : moyenne     **Chemin** : chaud (dans l'informer, sous son verrou : chaque événement de l'objet)
- **Preuve** : mesuré, objet dont les clés n'ont pas bougé : 10 clés 0,43 µs, 100 clés 74 µs, **1 000 clés 7,3 ms**.
- **Coût actuel** : l'exemple du commentaire (« the volumes on a node ») est le cas qui casse : un `Node` publie son statut souvent, et chaque clé d'après est cherchée depuis le début parmi celles d'avant. Pendant ces 7 ms, l'informer ne livre rien
  à personne. Le but n'est que d'éviter un réveil en double, que la file fusionne de toute façon.
- **Proposition** : regarder d'abord à la même place, ce qui règle le cas ordinaire (rien n'a bougé) en O(n) : 0,20 µs, 1,7 µs et **30 µs** mesurés aux mêmes tailles.
  ```csharp
  if (i >= before && ((i - before < before && EqualityComparer<TKey>.Default.Equals(keys[i], keys[i - before])) || (before <= 16 && keys.IndexOf(keys[i], 0, before) >= 0)))
      continue;
  ```
  Au-delà de 16 clés déplacées, réveiller deux fois coûte moins que chercher : la deuxième fois ne fait d'ordinaire qu'un `Pend` et un `Add` déjà sale. Effets visibles : une passe de plus si un worker a pris la clé entre les deux, et, avec une estampille de trace, un `ActivityLink` en double.

### OPE-13 — L'estampille de trace est analysée deux fois par événement, même quand elle n'a pas changé
- **Où** : `src/Evariops.Kubernetes/Operators/EdgeSources.cs:60-68`, `src/Evariops.Kubernetes/Diagnostics/TraceStamp.cs:40-53`
- **Gravité** : basse (seulement avec `traceAnnotation`)     **Chemin** : chaud (par événement)
- **Preuve** : mesuré : 288 B et 0,9 µs par événement (deux `ActivityContext.TryParse`, chacun deux sous-chaînes et deux identifiants).
- **Proposition** : comparer les annotations brutes, n'analyser que la nouvelle, et seulement si elle diffère : 0 B sur un événement ordinaire.
  ```csharp
  string? now = Raw(change.Current.Metadata), was = change.Previous is { } p ? Raw(p.Metadata) : null;
  if (now is not null && !string.Equals(now, was, StringComparison.Ordinal)) context = TraceStamp.Parse(now);
  ```
  Écart : une estampille illisible devient lisible sans changer de texte, ce qui n'existe pas.

### OPE-14 — Router un enfant vers son parent alloue le groupe de l'`apiVersion`, deux fois par événement
- **Où** : `src/Evariops.Kubernetes/Operators/Ownership.cs:113-117` (`GroupOf`, `apiVersion![..slash]`), appelé par `ControllerUid` (`:71`) depuis `OwnedResources.cs:150,152`
- **Gravité** : moyenne     **Chemin** : chaud (chaque événement de chaque enfant suivi par `Owns<TChild>()`, avant tout filtre)
- **Preuve** : mesuré : 32 B et 120 ns par appel pour `apps/v1` ; comparé sur place, **0 B et 12 ns**. `OnChange` l'appelle pour l'état d'avant et celui d'après : 64 B par événement, davantage pour un groupe long (`example.com` : 96 B, calcul).
- **Coût actuel** : contredit « Watch event MODIFIED dispatched : 0 B », budget mesuré sans enfant suivi. Seul le cas voulu alloue : l'enfant a bien un parent du bon `Kind`.
- **Proposition** :
  ```csharp
  private static bool IsOfGroup(ReadOnlySpan<char> apiVersion, string group)
  {
      int slash = apiVersion.IndexOf('/');
      return (slash < 0 ? default : apiVersion[..slash]).SequenceEqual(group);
  }
  ```

### OPE-15 — Une passe qui attend vraiment alloue ses machines à états : 248 B (`EntityRuntime`), 496 à 528 B (`Reconciler`)
- **Où** : `src/Evariops.Kubernetes/Operators/EntityRuntime.cs:451` (`PassAsync`), `Reconciler.cs:334` (`PassAsync`), `:406` (`BodyAsync`)
- **Gravité** : moyenne     **Chemin** : chaud (toute passe qui fait une entrée-sortie, c'est-à-dire presque toutes celles d'un `Reconciler`, dont `ObserveAsync` lit)
- **Preuve** : mesuré sur un thread, avec une attente recyclée pour ne compter que le moteur ; prototype : les deux fichiers copiés, trois attributs ajoutés

  | Passe qui attend une fois | Aujourd'hui | Prototype |
  |---|--:|--:|
  | `EntityRuntime.PassAsync` | 248 B, 594 ns | **0 B**, 434 ns |
  | `Reconciler` (`int`) | 496 B, 1 158 ns | **0 B**, 843 ns |
  | `Reconciler` (`ResourceKey`, détail en chaîne) | 528 B, 1 360 ns | **0 B**, 1 010 ns |

- **Coût actuel** : les tests d'allocation du dépôt ne le voient pas : leurs passes se terminent sans attendre.
- **Proposition** : ces méthodes sont internes et attendues une seule fois, ce qu'exige le constructeur recyclé :
  ```csharp
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal async ValueTask<bool> PassAsync(ResourceKey key, ReconcileContext context)
  ```
  De même pour `BodyAsync`, et `Reconciler.PassAsync` rendu `ValueTask`. Risque : les boîtes recyclées sont gardées par type et par cœur (quelques-unes). À ne pas étendre aux méthodes publiques, dont l'appelant pourrait attendre deux fois.

### OPE-16 — Un `Reconciler` garde 800 octets par clé au repos, dont la moitié d'anneau de trace vide
- **Où** : `src/Evariops.Kubernetes/Operators/Reconciler.cs:653` (`Math.Max(4, _count * 2)`), `:94` (`TraceDepth` 32), `VerdictTraceEntry`
- **Gravité** : moyenne     **Chemin** : mémoire au repos (proportionnelle aux clés)
- **Preuve** : mesuré : 800 B par clé après une passe (20 000 clés), dont environ 160 B pour la file ; `VerdictTraceEntry<int, Blocker>` = 104 B, `Verdict` = 40 B. L'anneau naît à 4 places, soit 440 B, pour une entrée occupée.
- **Coût actuel** : une clé stable n'aura jamais qu'une ou deux entrées, puisque `IsSameRest` fusionne ses passes. 100 000 clés au repos : 80 Mo, dont 31 de places vides. Au pire, une clé agitée garde 32 × 104 B = 3,3 Ko.
- **Proposition** : `Math.Max(1, _count * 2)` (1, 2, 4, 8…) : 312 B de moins par clé au repos (calcul), au prix de deux agrandissements pour celles qui bougent. Aucune trace perdue.

### OPE-17 — `EntityRuntime` recopie l'informer et tient un index que personne ne lit : 160 des 356 octets gardés par objet
- **Où** : `src/Evariops.Kubernetes/Operators/EntityRuntime.cs:98-99` (`_lastSeen`, `_keyByUid`), `:358-377` (`Remember`), `:208-209` (`KeyOfUid`, seul lecteur de l'index)
- **Gravité** : moyenne     **Chemin** : chaud (par événement et par passe) et mémoire au repos
- **Preuve** : mesuré, 20 000 `ConfigMap` au repos : 356 B par objet en plus de l'informer, dont `_lastSeen` 71 B et `_keyByUid` 89 B. Une recherche par `ResourceKey` coûte 24 à 36 ns, le hash d'un uid 30 ns.
- **Coût actuel** : `_keyByUid` ne sert qu'à router un enfant (`Owns<TChild>()`) ; sans enfant, il coûte 89 B par objet et un hash de 36 caractères par nouvel état. `_lastSeen` redouble le cache de l'informer pour un seul besoin : rendre à `DeletedAsync`
  le dernier état connu. Un événement et sa passe font ainsi cinq à six recherches (`_lastSeen` deux fois et une écriture, `_replaced`, `_keyByUid`, l'informer).
- **Proposition** : ne tenir `_keyByUid` que si `_owned.Count > 0` au démarrage (`KeyOfUid`, public, retombe sinon sur un parcours) : une condition, gain immédiat. Puis remplacer `_lastSeen` par les seuls **disparus** : `OnChange(Deleted)` y met l'objet que l'informer
  vient de rendre, la passe qui a prévenu le contrôleur l'en retire. À préserver, et c'est ce qui rend la seconde moitié délicate : la suppression manquée puis révélée par un re-listage (à la lecture, l'informer émet bien `Deleted` avec le dernier état connu : `InformerCore.cs:606-608` et `RemoveUnseen`),
  le nom repris (`_replaced`), et `SinceSuccess`, qui lit `_lastSeen.IsEmpty`. Non prototypé.

### OPE-18 — Un tiers d'une passe de `Reconciler` qui ne fait rien se passe à lire l'horloge
- **Où** : `src/Evariops.Kubernetes/Operators/Reconciler.cs:356` (`_progress.Mark`), `:401` (`AddAfter`, qui lit en `WorkQueue.cs:188`), `:502-505` (`Sweep`), `:448` (`GetUtcNow` du `Record`), `WorkQueue.cs:360,394` ; dans la boucle de `Sweep`, `:512` relit l'heure **par clé**
- **Gravité** : basse     **Chemin** : chaud
- **Preuve** : mesuré, avec une horloge qui compte : **6 lectures** par passe de `Reconciler` (5 `GetTimestamp`, 1 `GetUtcNow`), 5 pour `EntityRuntime`. Sur cette machine virtuelle une lecture coûte 60 à 70 ns, soit 390 ns sur les 1 060 ns d'une passe (réveil compris, sans délai).
  Ailleurs elle est souvent moins chère : la part, pas le compte, dépend de la machine.
- **Proposition** : une lecture à la fin de la passe, partagée : `long now = _time.GetTimestamp(); _progress.Mark(now); … Sweep(now);`, et `GetUtcNow` sorti de la boucle de `Sweep`. Deux lectures de moins sur six, sans rien changer au sens.

### OPE-19 — Donner sa place à un Event de plus parcourt toute la mémoire de l'enregistreur, sous son verrou, à chaque nouvel Event
- **Où** : `src/Evariops.Kubernetes/Operators/EventRecorder.cs:388-416` (`MakeRoom`), appelé par `Record` (`:195`)
- **Gravité** : moyenne     **Chemin** : tiède (tout nouvel Event une fois la mémoire pleine, c'est-à-dire en régime permanent pour un opérateur qui parle de plus de `Remembered` objets)
- **Preuve** : mesuré, coût de `Record` d'un Event nouveau

  | `Remembered` | Il reste de la place | Mémoire pleine |
  |--:|--:|--:|
  | 1 024 | 1,6 µs | 14,7 µs |
  | 4 096 | 3,6 µs | 75,6 µs |
  | 16 384 | 2,4 µs | 457 µs |

- **Coût actuel** : un parcours complet pour libérer **une** entrée. L'appelant est une passe de réconciliation : une tempête d'Events distincts fait passer tous les workers l'un derrière l'autre par ce parcours.
- **Proposition** : les entrées inactives dans une liste chaînée, dans l'ordre de `LastObserved` (déplacée en queue par `Observe`, retirée par `Enqueue` et le report) : la plus ancienne est en tête, et celles passées `ForgetAfter` aussi. O(1), un nœud intrusif à la place du `LinkedListNode`
  séparé. À défaut, libérer un huitième d'un coup : le même parcours, 512 fois plus rare à 4 096, mais des séries oubliées plus tôt que nécessaire.

### OPE-20 — Le nom d'un Event est calculé sous le verrou, en une dizaine d'allocations
- **Où** : `src/Evariops.Kubernetes/Operators/EventRecorder.cs:200` (appel, sous `_gate`), `:653-694` (`EventName`)
- **Gravité** : basse     **Chemin** : tiède (chaque Event nouveau)
- **Preuve** : mesuré : 2,39 µs et 1 040 B ; en une passe sur des spans, 1,78 µs et **104 B** (le nom seul), noms identiques vérifiés sur le jeu d'essai (majuscules, points, tirets, longueurs extrêmes). SHA-256 fait l'essentiel du reste.
- **Coût actuel** : `string.Join`, le tableau UTF-8, un `Split`, un `StringBuilder` par étiquette, `Trim`, `ToHexStringLower`.
- **Proposition** : écrire l'identité en UTF-8 et le nom dans deux tampons de pile (`stackalloc` jusqu'à 1 Ko, `ArrayPool` au-delà), et calculer **avant** le verrou… seulement si l'entrée manque, donc après une première recherche. Le nom et le hash ne doivent pas changer : c'est par eux qu'une série continue après un redémarrage.

### OPE-21 — Comparer deux cartes d'étiquettes égales passe par la table de hachage pour chaque paire
- **Où** : `src/Evariops.Kubernetes.Client/Informers/ResourceChange.cs:87-105` (`SameMap`), appelé par `EntityRuntime.cs:351` à chaque `Updated` (fichier du lot 02, instruit ici parce que le moteur en est l'appelant chaud)
- **Gravité** : basse     **Chemin** : chaud (deux fois par événement : étiquettes, annotations)
- **Preuve** : mesuré : 4 paires 208 → 117 ns ; 10 paires 408 → 251 ns ; 3 annotations de 1 500 caractères 322 → 285 ns.
- **Coût actuel** : les deux dictionnaires viennent du même objet lu deux fois dans le même ordre (le serveur trie les clés) : la comparaison dans l'ordre suffit presque toujours.
- **Proposition** : avancer les deux énumérateurs ensemble tant que clé et valeur sont égales, et ne passer à `TryGetValue` qu'à partir de la première paire déplacée. Même réponse, aucune allocation (énumérateurs structs).

### OPE-22 — [BUG] `ChangeRelay<T>.Pending` lève toujours `NotSupportedException`

> **Corrigé depuis** : le relais compte lui-même les changements reçus que tous les abonnés n'ont pas encore eus. Test : `What_a_slow_subscriber_has_not_had_is_pending`.
- **Où** : `src/Evariops.Kubernetes/Operators/EdgeSources.cs:160` (canal `SingleReader = true`), `:178` (`Pending => _changes.Reader.Count`)
- **Gravité** : moyenne (membre public inutilisable, et c'est la seule mesure du retard du relais)     **Chemin** : froid
- **Preuve** : mesuré, .NET 11 : `ChangeRelay.Pending: NotSupportedException`. Le canal non borné à lecteur unique ne sait pas compter (`Reader.CanCount` est faux). Aucun test ne lit la propriété.
- **Proposition** : compter soi-même : `Interlocked.Increment` à l'écriture, `Decrement` après la distribution (`Pending` dit alors aussi le changement en cours), plutôt que `SingleReader = false`, qui prend un verrou par changement.

### OPE-23 — [BUG] Une période d'amortissement nulle n'est pas refusée : le premier retour d'une clé tue un worker

> **Corrigé depuis** : une période nulle ou négative est refusée à la construction quand l'amortissement est actif, et une période plus courte que l'horloge vaut une unité. L'arrêt de tout le runtime par le premier worker mort n'a pas été ajouté. Test : `A_damping_needs_a_period`.
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:82-92` (le constructeur valide les trois autres options), `:471` (division par `_dampingPeriod`) ; aussi par `ReconcilerOptions.DampingPeriod`
- **Gravité** : basse (mauvaise configuration)     **Chemin** : froid
- **Preuve** : mesuré : `DivideByZeroException` sortie de `TryTake` ; dans un `EntityRuntime`, une passe, puis `RunAsync` en faute une fois **tous** les workers morts, la clé perdue. Avec du travail réparti, les premiers meurent en silence : `WhenAll` attend les autres.
- **Proposition** : `ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.DampingPeriod, TimeSpan.Zero)` quand `DampingBurst > 0`. Et, pour toute exception inattendue de la file, que le premier worker mort arrête le runtime (`Task.WhenEach`, ou un jeton lié annulé dans le `catch`) au lieu de le laisser tourner diminué.

### OPE-24 — Petites allocations et petits coûts par passe ou par événement
Gravité **basse** pour tous.
- **Portée de journal par passe** : `EntityRuntime.cs:398` ouvre `BeginObjectScope` à chaque passe ; sous `Hosting` (`Logging.cs:40`) cela fait 193 B par passe (mesuré : 991 contre 798 B), même si aucun journal n'est écrit. Proposition : un objet de portée par worker, dont on change les champs… impossible si un fournisseur garde la portée après la passe
  (journal asynchrone) ; donc plutôt une option pour s'en passer. *Lecture.*
- **`"reconcile " + _kind`** : `EntityRuntime.cs:404`, `Reconciler.cs:344`. Une concaténation par passe tracée ; un champ `readonly` suffit. *Lecture.*
- **Énumérateur boîté** : `foreach` sur `IReadOnlyList<>` : 32 B par passe d'un finaliseur qui a un ancien identifiant (`EntityRuntime.cs:556`, mesuré : 0 → 32 B), 40 B par `Conditions.Set` ou `Find` sur une `List` (`Conditions.cs:39`, mesuré). Une boucle `for` les supprime.
- **`Failpoints` sans point armé** : `Failpoints.cs:107` teste `_armed.IsEmpty` pour éviter une recherche ; or `ConcurrentDictionary.IsEmpty` prend **tous** les verrous quand il est vide : 138 ns, contre 21 ns pour la recherche évitée (mesuré). Retirer le test. (Le défaut, `Failpoints.None`, coûte 5 ns.)
- **`ResyncEdgeSource`** (`EdgeSources.cs:133-136`) réveille toutes les clés d'un coup, sans l'étalement que `EntityRuntime` prend soin de faire (`EntityRuntime.cs:534`) : une vague de passes et de lectures à chaque période. Proposition : `AddAfter` avec un décalage tiré dans la période. *Lecture.*
- **`FutileActionBreaker.KeyFor`** (`:50`) concatène une chaîne par vérification ; une surcharge `(string action, string target)` avec une clé `readonly record struct` l'évite. *Lecture.*
- **`EventRecorder`** : `Release` (`:418-429`) signale toujours le seul worker, qui fait un tour à vide après chaque écriture ; `Drop` (`:620-624`) construit un `TagList` même sans auditeur ; `WaitAsync` crée deux `CancellationTokenSource` par attente bornée. Tous plafonnés par le débit d'écriture. *Lecture.*
- **`SecretReader`** (`:72-73`) : `TryAdd` puis l'indexeur ; `CollectionsMarshal.GetValueRefOrAddDefault` fait un seul hash. *Lecture.*
- **`OperatorTelemetry.Measure`** (`EntityRuntime.cs:661-679`) : un `Dictionary` et une `List` par jauge et par collecte, cinq fois. Négligeable toutes les 15 s. *Lecture.*

## Challengé et conservé

**Le verrou unique de la file.** Débit d'un cycle complet (prendre, finir, rajouter) sur une clé toujours prête, meilleur de quatre essais, 10 000 clés ; « une file par worker » est la borne haute de toute fragmentation (aucun partage) :

| Workers | Aujourd'hui | Prototype, un verrou | Aujourd'hui, une file par worker | Prototype, une file par worker |
|--:|--:|--:|--:|--:|
| 1 | 2,66 M/s, 358 ns de CPU | 4,01 M/s, 241 ns | 2,81 M/s | 4,23 M/s |
| 2 | 1,75 M/s, 773 ns | 2,08 M/s, 823 ns | 4,61 M/s | 6,65 M/s |
| 4 | 2,45 M/s, 409 ns | 3,25 M/s, 298 ns | 5,44 M/s | 8,37 M/s |
| 16 | 2,02 M/s, 558 ns | 3,53 M/s, 281 ns | | |
| 64 | 2,02 M/s, 535 ns | 2,79 M/s, 365 ns | | |
| 4, passe de 20 µs | 0,100 M/s, 1,1 contention pour 1 000 passes | 0,078 M/s, 0,7 | 0,107 M/s | 0,131 M/s |

Avec 100 000 clés : 2,48 (1 worker), 2,20 (4), 1,56 (16), 1,59 M/s (64), contre 3,47, 2,55, 2,57 et 2,37 pour le prototype. Donc, sans travail, le verrou **ne passe pas à l'échelle** : il plafonne vers 2 M/s et un second worker fait même baisser le débit, là où des files séparées
doublent. Mais dès 20 µs de travail par passe l'écart se perd dans le bruit (les lignes à 20 µs dépendent des cœurs obtenus, 1,7 à 2,8 selon l'essai), et une vraie passe coûte au moins une requête, soit 100 µs à 10 ms, sous un limiteur de débit. Fragmenter casserait l'ordre global, la file urgente servie d'abord
et le minuteur unique, pour un plafond que rien n'atteint. Le gain utile est ailleurs : moins de travail sous le verrou (OPE-3, OPE-5, OPE-6).

- **`IValueTaskSource` recyclé, tas indexé, listes intrusives** : retenus (OPE-3, 5, 6), prototypés ensemble.
- **Roue de timers** : écartée. Le tas quaternaire indexé fait un report en O(log n) sur des nœuds de 16 octets ; une roue perd la précision ou demande plusieurs niveaux, pour des délais de 5 ms à 24 h.
- **Un `Complete(clé, succès, délai)`** à la place de `Done` puis `AddAfter` : prototypé, 301 contre 297 ns. Aucun gain : deux prises d'un verrou libre ne se voient pas.
- **Tas `PriorityQueue` avec retrait** (`Remove`) au lieu d'un tas indexé : O(n) par report. Non.
- **`Dictionary` + `Entry` par clé** : une recherche par opération, l'entrée reste en place, 157 B par clé au repos. Bon.
- **Amortissement par seau à jetons, division entière** : une division par passe, rien à côté de l'horloge.
- **`Resync` ±20 %** : nécessaire, évite la vague ; un `Random.Shared` par passe.
- **`_time` partout au lieu de `Stopwatch`** : c'est ce qui rend le moteur testable à horloge manuelle.
- **`ConcurrentDictionary` de `KeyState` à côté de la file** (`Reconciler`) : deux recherches de plus (environ 50 ns) ; fusionner lierait la file, publique, au type de verdict.
- **Verrou par `KeyState`** : presque jamais disputé (une passe par clé) ; protège les sources qui réveillent pendant la passe.
- **`Verdict` et `ActionResult` en structs et enregistrements** : `Verdict` fait 40 B et se copie quelques fois par passe : invisible à côté d'une lecture d'horloge.
- **Le texte du verdict formaté à chaque transition seulement** (`Speak`) : à la lecture, une clé stable n'écrit ni ne formate rien.
- **`MergePatch.Diff` avant l'écriture d'un statut** : c'est lui qui évite la requête et le réveil de soi-même. Seules les sérialisations autour sont de trop (OPE-9).
- **SHA-256 pour le nom d'un Event** : un hash plus rapide changerait les noms, donc couperait les séries en cours à la mise à jour.
- **Regroupement des Events par clé de huit champs** : hash de 137 ns, une répétition coûte 303 ns et 0 B. Se limiter à l'uid gagnerait peu et confondrait deux raisons.
- **`EventRecorder` à un seul worker, deux CTS par attente** : borné par le débit autorisé, quelques écritures par seconde.
- **`Finalizers`, `OwnerReferences.SetController`, `Children`** : une requête par appel ; rien à gagner côté CPU.
- **Génériques et taille AOT** : dans `AotOperator` (18 Mo), tout le moteur pèse 0,19 Mo de code (`EventRecorder` 36 Ko, `EntityRuntime` 35, `StatusWriter` 27, `Reconciler` 26, `WorkQueue` 22 pour ses deux instances). Un `WorkQueue` par type de clé coûte 11 Ko : partager le code n'est pas justifié.
- **`CrdInstaller`, `SchemaGate`, `Probes`, `Failpoints.Parse`** : froids, au démarrage ou à la sonde ; leurs chaînes ne comptent pas. La sonde de file, elle, passe par OPE-5.

## Non vérifié

- Le gain d'OPE-16 est un calcul ; la seconde moitié d'OPE-17 et les lignes marquées *lecture* d'OPE-24 n'ont pas de prototype.
- Rien n'a été mesuré à l'exécution en Native AOT (seules les tailles l'ont été) ni sous arm64, ni avec .NET 10 : tout vient de .NET 11, CoreCLR, Linux x64.
- Le prototype de file passe la suite complète ; les autres prototypes n'ont que les vérifications citées dans leur constat.

## Couverture

| Fichier | Lignes | Lu | Constats |
|---|--:|---|---|
| `Operators/Conditions.cs` | 129 | entier | OPE-24 |
| `Operators/Controllers.cs` | 163 | entier | aucun (contrats) |
| `Operators/CrdInstaller.cs` | 241 | entier | aucun (froid) |
| `Operators/EdgeSources.cs` | 249 | entier | OPE-12, 13, 22, 24 |
| `Operators/EmptiedObjects.cs` | 200 | entier | OPE-11 |
| `Operators/EntityRuntime.cs` | 712 | entier | OPE-5, 7, 15, 17, 18, 21, 24 |
| `Operators/EventRecorder.cs` | 818 | entier | OPE-19, 20, 24 |
| `Operators/Failpoints.cs` | 173 | entier | OPE-24 |
| `Operators/Finalizers.cs` | 162 | entier | OPE-24 (énumérateur, chez l'appelant) |
| `Operators/FutileActionBreaker.cs` | 266 | entier | OPE-24 |
| `Operators/OwnedResources.cs` | 205 | entier | OPE-14 (appelant) |
| `Operators/Ownership.cs` | 166 | entier | OPE-14 |
| `Operators/Probes.cs` | 205 | entier | OPE-5 (appelant) |
| `Operators/Reconciler.cs` | 689 | entier | OPE-7, 15, 16, 18, 23, 24 |
| `Operators/SecretReader.cs` | 76 | entier | OPE-24 |
| `Operators/StatusWriter.cs` | 467 | entier | OPE-8, 9, 10 |
| `Operators/Verdict.cs` | 165 | entier | aucun |
| `Operators/WorkQueue.cs` | 522 | entier | OPE-1 à 6, 23 |
| `Internal/CallDeadline.cs` | 40 | entier | OPE-7 |
| `Internal/MetadataPatch.cs` | 47 | entier | aucun (un tampon par requête) |
| `Diagnostics/BaseTelemetry.cs` | 23 | entier | aucun |
| `Diagnostics/TraceStamp.cs` | 73 | entier | OPE-13 |

Chemins sous `src/Evariops.Kubernetes/`. Total : 22 fichiers, 5 791 lignes.
