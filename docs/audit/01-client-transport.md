# Lot 1 — Client : transport et informers

> Le chemin de lecture d'un événement est bien tenu : ni boxing, ni DOM, un parseur chaud, une distribution à 0 octet. Le coût restant
> est ailleurs : dans ce qui est décodé puis jeté (`managedFields`), dans ce qui entoure chaque requête (URL, `Uri`, machines à états
> async), dans les réglages réseau, et dans ce que chaque watch garde en mémoire. Les budgets actuels ne voient pas les deux premiers :
> ils mesurent un gestionnaire synchrone et un pod sans `managedFields`.

Sonde : pod réaliste de 1 409 octets en événement, 2 518 avec ses `managedFields` (contrôleur et kubelet). .NET 11, JIT, sans
compilation par paliers. « Variante » désigne un prototype compilé dans une copie du dépôt, jamais dans `src/`.

## Constats

### CLI-1 — `managedFields` est décodé à chaque événement, puis jeté
- **Où** : `src/Evariops.Kubernetes.Client/Informers/InformerCore.cs:593`
- **Gravité** : haute     **Chemin** : chaud (par événement de watch et par objet listé)
- **Preuve** : mesuré
- **Coût actuel** : `KeepManagedFields` vaut `false` par défaut, mais l'objet est d'abord entièrement matérialisé, puis
  `metadata.ManagedFields = null`. L'API server envoie toujours ce champ : c'est le cas normal.

  | Décodage d'un événement | Octets | Temps |
  |---|--:|--:|
  | sans `managedFields` | 4 480 | 8,2 µs |
  | avec, lus puis jetés (aujourd'hui) | **8 208** | 11,4 µs |
  | avec, sautés (variante) | **4 552** | 6,6 µs |

- **Proposition** : un codec écrit à la main pour `V1ManagedFieldsEntry`, comme `RawJson` et `KubeTime` en ont un, qui fait
  `reader.Skip()` quand un drapeau `[ThreadStatic]` est levé. L'informer le lève autour du décodage, qui est synchrone, et le baisse dans
  un `finally`. Ni l'API publique ni SimdJson ne changent. Même constat, vu du modèle : DAT-1.

### CLI-2 — La fenêtre HTTP/2 par défaut plafonne le débit des listes

> **Corrigé depuis** : `InitialHttp2StreamWindowSize` vaut 1 Mio. Test : `HandlerTests`.
- **Où** : `src/Evariops.Kubernetes.Client/Internal/Connections.cs:93`
- **Gravité** : haute hors du cluster, moyenne dedans     **Chemin** : tiède (chaque page de liste, chaque rafale de watch)
- **Preuve** : mesuré, Kestrel derrière un relais qui ajoute la latence. Page de 1 Mio, comme `ListOptions.PageBytes` en demande :

  | Aller-retour | 64 Kio (défaut de .NET) | 1 Mio | Gain |
  |---|--:|--:|--:|
  | 1 ms | 9,7 ms | 5,7 ms | ×1,7 |
  | 5 ms | 26,5 ms | 10,4 ms | ×2,5 |
  | 20 ms | 86,0 ms | 23,5 ms | ×3,7 |

- **Coût actuel** : chaque réponse est un flux neuf qui repart de 65 535 octets ; l'agrandissement dynamique de .NET n'a pas le temps de
  servir sur une page. Le client Go part de 4 Mio. Au-delà de 1 Mio, rien de plus : la page y tient.
- **Proposition** : `InitialHttp2StreamWindowSize = 1 << 20` dans `CreateHandler`. C'est un crédit, pas une allocation. Une ligne.

### CLI-3 — [BUG] Un appelant annulé dans le limiteur de débit garde son jeton

> **Corrigé depuis** : `TokenBucket.WaitAsync` rend le jeton quand l'attente est annulée, et la requête passe par lui. Test : `A_request_cancelled_in_the_rate_limiter_gives_its_token_back`.
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.cs:300` et `:308`, `Internal/TokenBucket.cs:42`
- **Gravité** : moyenne     **Chemin** : tiède (dès que le limiteur retient)
- **Preuve** : mesuré à l'horloge manuelle : 100 attentes annulées, et l'appelant suivant attend **5 050 ms** au lieu de 50.
- **Coût actuel** : `Reserve()` débite avant l'attente, et `Task.Delay` annulé ne rend rien. Une vague d'annulations (délai de passe
  dépassé, perte du bail) freine les suivants pour des requêtes jamais parties.
- **Proposition** : `Refund()` sous le même verrou (`_tokens = Math.Min(_burst, _tokens + 1)`), appelé dans un `catch
  (OperationCanceledException)` autour du `Task.Delay`. `TokenBucket.WaitAsync` n'a pas d'appelant dans `src/` : à supprimer ou à réparer.

### CLI-4 — Construire l'URL coûte plus que la requête
- **Où** : `src/Evariops.Kubernetes.Client/Internal/RequestUri.cs`, `KubernetesApi.cs:324`
- **Gravité** : moyenne     **Chemin** : chaud (par requête)
- **Preuve** : mesuré

  | | Aujourd'hui | Variante |
  |---|--:|--:|
  | URL d'un GET | 472 B, 205 ns | 160 B, 136 ns |
  | URL d'un PATCH avec `fieldManager` | 808 B, 278 ns | 496 B, 264 ns |
  | `new Uri`, `PathAndQuery`, `IdnHost` | 304 B, 598 ns | 304 B, 392 ns |

- **Coût actuel** : `StringBuilder` et son tableau, ajout caractère par caractère, un second `StringBuilder` pour la requête ; puis `Uri`
  canonicalise un chemin que `CheckSegment` et `AppendSegment` ont déjà validé et échappé.
- **Proposition** : `DefaultInterpolatedStringHandler` sur `stackalloc char[256]`, un `SearchValues<char>` pour copier d'un bloc un segment
  sans échappement, et `UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }`. Écrire la requête dans le même tampon
  ramènerait le PATCH vers 220 B. Les 325 tests du client passent sur ces points. `SendAsync` public doit garder la canonicalisation : là,
  le chemin vient de l'appelant.
- **Aller plus loin** : un renouvellement de bail vise toujours la même URL. Un `Uri` gardé par l'électeur en supprime tout le coût.

### CLI-5 — Cinq machines à états par requête, que les budgets ne voient pas
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.cs:246` et suivantes
- **Gravité** : moyenne     **Chemin** : chaud (par requête)
- **Preuve** : mesuré, tous threads confondus. Le gestionnaire de test des budgets répond de façon synchrone, donc rien n'est mis sur le
  tas ; un vrai réseau suspend toujours. Total d'un appel, objet et plancher du gestionnaire compris :

  | | synchrone (budgets) | asynchrone (production) | variante CLI-4 + élision | + `runtime-async` |
  |---|--:|--:|--:|--:|
  | `GET V1Pod` | 6 024 B | **7 533 B** | 6 895 B | 6 717 B |
  | `PATCH V1Pod` | 6 584 B | **8 059 B** | 7 406 B | 7 156 B |

  Hors objet (4 480 B) et plancher asynchrone (874 B), un GET coûte donc environ 2 180 B à la bibliothèque, et non 1 224.
- **Proposition** : (a) `SendAsync` ne devient `async` que s'il y a un écouteur de traces, sinon il rend `SendCoreAsync` tel quel ;
  (b) voir CLI-6 ; (c) un budget asynchrone à côté de l'actuel (TOU-1).

### CLI-6 — `runtime-async` est disponible en .NET 11 et n'est pas utilisé

> **Corrigé depuis** : voir TOU-15.
- **Où** : `src/*/*.csproj`
- **Gravité** : moyenne     **Chemin** : chaud
- **Preuve** : mesuré, en ajoutant seulement `<Features>runtime-async=on</Features>` à la cible `net11.0` de `Client`
- **Coût actuel / gain** : sans toucher au code, 360 B de moins par GET et 442 B par PATCH ; assembly réduite de 1 439 232 à 1 387 520
  octets (−3,6 %). Les 325 tests du client passent.
- **Proposition** : l'activer pour `net11.0` seulement. Microsoft documente que `net11.0` n'a plus besoin d'`EnablePreviewFeatures`, et
  compile ses propres bibliothèques ainsi. L'effet se retrouve en Native AOT (.NET 11, linux-x64) : un GET passe de 7 608 à 7 163 B (−445) et un PATCH de 8 113 à 7 601 B (−512), avec un gestionnaire asynchrone. Activé dans
  tous les paquets, le binaire de `samples/AotOperator` passe de 18 210 688 à 18 017 360 octets (−1,1 %) et `generate` écrit les mêmes
  16 fichiers à l'octet près. Les temps ne sont pas donnés : machine partagée, écarts dans les deux sens. La réserve
  habituelle, le comportement en AOT, est levée par le lot 07 (TOU-15) : le binaire ainsi compilé rejoue le contrat contre un vrai
  Kubernetes 1.38.0, 77 cas sur 77, douze fois sur douze. Reste `evprof`, l'outil de profils du dépôt, à revalider.

### CLI-7 — Un gros événement est relu depuis son début à chaque fragment reçu
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:85` et `:129`
- **Gravité** : moyenne     **Chemin** : tiède (ConfigMap, Secret Helm, CRD volumineux)
- **Preuve** : mesuré, événement livré en trames de 16 Kio

  | Taille | Décoder | À travers le watch |
  |---|--:|--:|
  | 100 Ko | 40 µs | 61 µs |
  | 400 Ko | 113 µs | 369 µs |
  | 1 Mo | 357 µs | 1 397 µs |
  | 1,5 Mo | 625 µs | 3 095 µs |

- **Coût actuel** : `TryReadLine` cherche `\n` dans tout le tampon à chaque lecture : O(n²) en nombre de fragments. Une partie de l'écart
  est la copie des segments en un seul tableau, qui reste linéaire.
- **Proposition** : retenir la longueur déjà parcourue sans `\n` et reprendre là (`buffer.Slice(scanned).PositionOf(...)`), remise à zéro
  à chaque ligne trouvée.

### CLI-8 — Un watch au repos immobilise 66 Ko, et garde cinq fois son plus gros événement
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:63`, `:65`, `:123`
- **Gravité** : moyenne     **Chemin** : mémoire résidente
- **Preuve** : mesuré
- **Coût actuel** :
  - le `PipeReader` attend avec un tampon de 64 Kio loué : **66 506 B par watch** au repos, contre **520 B** avec `useZeroByteReads` ;
  - le parseur du watch garde 0,5 Mo après un événement de 100 Ko, 2,5 Mo après 500 Ko, 7,5 Mo après 1,5 Mo, et n'est lâché
    qu'au-delà de 16 Mio. Dix watches de types volumineux peuvent retenir des dizaines de Mo pour des événements passés.
- **Proposition** : `useZeroByteReads: true` (à valider contre un vrai API server), et le parseur du thread pour un petit événement,
  `LargeParsers` au-delà de `JsonCodec.SmallDocument` : il ne sert jamais à travers un `await`.

### CLI-9 — La première page d'une liste ignore la taille des objets
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:76`
- **Gravité** : moyenne     **Chemin** : tiède (`ListAllAsync`, `EnumerateAsync`, informer en mode paginé)
- **Preuve** : mesuré, 300 objets

  | Objet | Première page | Alloué | Lu |
  |---|--:|--:|--:|
  | 10 Ko | 1,0 Mio | 25 Mio | 3 Mio |
  | 50 Ko | 4,8 Mio | 103 Mio | 14 Mio |
  | 200 Ko | **19,1 Mio** | **410 Mio** | 57 Mio |

- **Coût actuel** : `FirstPage = 100` quelle que soit la taille. Le parseur de cette page dépasse le budget de 32 Mio, est construit pour
  elle puis jeté ; et le `PageSizer` oublie tout à la fin de la liste, donc chaque liste recommence.
- **Proposition** : première page de 20, puis la taille calculée ; et retenir la plus grande taille moyenne par `ResourceDescriptor`
  dans le client, pour que la deuxième liste parte juste.

### CLI-10 — Le budget de grands parseurs n'est jamais rendu
- **Où** : `src/Evariops.Kubernetes.Client/Internal/LargeParsers.cs:14`, `:25`
- **Gravité** : moyenne     **Chemin** : mémoire résidente
- **Preuve** : mesuré : 23,9 Mio encore retenus après une seule liste de 14 Mio
- **Coût actuel** : jusqu'à 32 Mio pour la vie du processus après une liste au démarrage, dans des pods souvent limités à 64 ou 128 Mio.
  `Rent` prend aussi le premier parseur libre, pas le plus proche de la taille demandée : une petite réponse peut occuper le grand.
- **Proposition** : rendre les parseurs lors d'une collection de génération 2 (comme `ArrayPool.Shared`), et choisir par taille.

### CLI-11 — Un `PATCH` typé `PartialObjectMetadata` reçoit l'objet complet

> **Corrigé depuis** : `PatchCoreAsync` demande les métadonnées seules quand le type n'est qu'elles. Le faux serveur répond de même à `POST`, `PUT` et `PATCH`, et le cas de contrat `PartialMetadata` le vérifie contre un vrai API server 1.38.0.
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs`, `PatchCoreAsync` ; appelants : `SecretBackedAuthority.cs:130`,
  `LeaderElector.cs:488`, `EventRecorder.cs:589`, `ExecutionEpoch.cs:356`, `LeaseHeartbeat.cs:82`
- **Gravité** : moyenne     **Chemin** : tiède
- **Preuve** : mesuré, en-têtes envoyés : `GET … Accept: application/json;as=PartialObjectMetadata`, mais `PATCH … Accept:
  application/json`
- **Coût actuel** : l'API server renvoie tout l'objet, que le client parcourt pour n'en garder que les métadonnées. Pour un Secret, ses
  données traversent le réseau et un tampon du pool, alors que `docs/runtime.md` présente ce type comme ce qui les garde hors du processus.
- **Proposition** : passer `accept: descriptor.IsMetadataOnly ? AcceptPartialObjectMetadata : null` dans `PatchCoreAsync`. À valider par la
  suite de contrat. Exposer la même chose aux applications qui ignorent la réponse d'une écriture (`EventRecorder` crée des Events
  complets et jette l'objet relu).

### CLI-12 — Le délai d'une requête : deux objets et un timer, sans réemploi
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.cs:319`
- **Gravité** : basse     **Chemin** : chaud (par requête)
- **Preuve** : mesuré : 192 B et 200 ns, contre 0 B et 150 ns avec un `CancellationTokenSource` réemployé par `TryReset()`
- **Proposition** : un petit pool de `Deadline` ; ne rendre que ceux dont `TryReset()` réussit. Risque à tenir : une réponse détachée
  (`Detach`) ne doit plus toucher un délai rendu. À faire après CLI-4 et CLI-5.

### CLI-13 — `GetByIndex` prend le verrou des événements et boxe un énumérateur
- **Où** : `src/Evariops.Kubernetes.Client/Informers/InformerCore.cs:198`, `ResourceIndex.cs:60`
- **Gravité** : moyenne     **Chemin** : chaud pour les applications qui indexent (aucun appel dans `src/`)
- **Preuve** : mesuré : 246 ns et 136 B pour 3 objets, dont 40 B d'énumérateur (`HashSet` rendu en `IReadOnlyCollection`). Verrou : lecture
- **Coût actuel** : `_changes` est tenu pendant l'application d'un événement, **abonnés compris**, et pendant la comparaison d'une liste
  entière. Une passe qui interroge un index attend donc le code des abonnés. `ByOwnerUid` sur 10 000 pods : 173 B par objet, surtout un
  `HashSet` par propriétaire de trois enfants.
- **Proposition** : rendre le `HashSet` concret supprime le boxing. Pour le verrou : `ConcurrentDictionary<string, T[]>` à tableaux
  remplacés d'un bloc, lu sans verrou, qui évite aussi la seconde recherche par clé et coûte moins de mémoire aux petites listes.

### CLI-14 — Petits coûts par requête ou par événement
- **Gravité** : basse     **Chemin** : chaud
- **Preuve** : IL ou mesure, indiquée
- `KubernetesApi.cs:384` : `Record(…, object status, …)` boxe le code de statut à chaque requête, métriques éteintes ou non : 24 B (IL
  `box System.Int32`). Tester `RequestDuration.Enabled` chez l'appelant.
- `Internal/JsonBodyContent.cs:36` : le corps d'un patch est recopié dans un tampon loué, alors que `patch.Body` vit pendant tout
  l'appel. Un `HttpContent` sur la mémoire du patch évite la copie et le `PooledBufferWriter` (lecture).
- `KubernetesApi.cs:542` : `Rent(ContentLength)` rend un tableau exact quand la longueur est une puissance de deux ; il est alors doublé et
  recopié pour constater la fin. `Rent(longueur + 1)` (lecture).
- `KubernetesApi.cs:498` : les en-têtes `Impersonate-Extra-*` sont concaténés et échappés à chaque requête ; les préparer une fois (lecture).
- `CustomResource.cs:84` et `:88` : `apiVersion` et `kind` donnent deux chaînes neuves par objet, toujours les mêmes. Comparer aux
  octets du descripteur et rendre sa chaîne : ~96 B par événement (lecture, voir DAT-2).
- `InformerCore.cs:455` : `watchdog.Change` à chaque événement passe par le verrou de la file des timers. Laisser le timer échoir et
  comparer `_heardAt` au réveil ne coûte rien par événement (lecture).
- `InformerCore.cs:596` et `:615` : la clé est hachée deux fois par événement, plus une par index, à 25 ns chacune (mesuré).
- `InformerCore.cs:402`, `KubernetesApi.Verbs.cs:123` : `HashSet` et `List` sans capacité, alors que la taille ou `remainingItemCount` est
  connue (lecture).

## Conception

### CLI-D1 — Ne pas décoder une `spec` qui n'a pas changé
Sur un événement de pod, la `spec` pèse 4 472 − 2 608 = **1 864 B, 42 % des allocations** (mesuré), et l'immense majorité des
`MODIFIED` sont des changements de statut. L'API server écrit `metadata` avant `spec` : au moment de la lire, le décodeur connaît déjà
l'`uid` et la `generation`. Si l'objet en cache a les mêmes, sa `spec` peut être reprise et le texte sauté. Avec CLI-1, un événement
passerait de 8 208 à environ 2 700 B. Condition : une liste de types où `generation` couvre toute la `spec`, donc une option par type et
jamais un défaut silencieux.

### CLI-D2 — Un limiteur client actif par défaut
`RateLimit = new(20, 30)` (`KubernetesApiOptions.cs:163`) borne un opérateur à environ 7 changements par seconde, selon
`docs/performance.md`. Kubernetes arbitre côté serveur par « API Priority and Fairness », et `controller-runtime` a retiré ce défaut en
v0.21 (relevé sur des miroirs de ses notes de version, à confirmer à la source). C'est le premier plafond de débit de la bibliothèque,
avant toute allocation. Recommandation : pas de limite par défaut, la limite restant une option.

### CLI-D3 — Le jeton d'un plugin `exec` est renouvelé en bloquant
`ExecCredentialSource.cs:105` : à `RefreshAt`, toutes les requêtes attendent le plugin (souvent des centaines de ms), alors que le jeton
en cache est encore valide pour un dixième de sa vie. Servir le jeton courant et renouveler derrière supprime ce pic.

### CLI-D4 — `DeepCopy` par aller-retour JSON
`KubernetesResources.cs:16` : 10,8 µs et 4 512 B pour un pod, soit une écriture et une lecture complètes. La copie est ce que la
bibliothèque demande de faire avant toute modification. Une copie engendrée champ à champ partagerait les chaînes,
immuables : bien moins d'octets, et une fraction du temps (non prototypé ici). Instruit dans le lot 2.

## Challengé et conservé

- **Pas de compression** (`AutomaticDecompression.None`) : bon choix dans le cluster, où le CPU coûte plus que le réseau. Une option servirait
  hors du cluster.
- **`HttpMessageInvoker` plutôt que `HttpClient`** : évite un `CancellationTokenSource` lié et la mise en tampon.
- **Un `AuthenticationHeaderValue` par jeton** : correct ; le verrou, pris une fois par requête, est négligeable devant elle (lecture).
- **Décodage par segment, copie seulement si la ligne est à cheval** : correct.
- **`ConcurrentDictionary` du cache** : lecture sans verrou (38 ns), et mise à jour en place sans allocation.
- **`ResourceChange<T>` par `in`, délégué dédié** : aucune copie ni allocation dans la distribution (0 B mesuré).
- **Journalisation par gestionnaire d'interpolation** : rien n'est formaté au niveau éteint (lecture ; 0 B selon `docs/performance.md`).
- **Informer en liste diffusée (`sendInitialEvents`) par défaut** : le bon choix, il évite les grandes pages et leurs parseurs.
- **Partager les sous-arbres inchangés après décodage** : essayé, **sans gain fiable** (pauses GC de 899 et 853 ms sans, 887 et 620 ms avec,
  300 000 événements). Le gain est en amont, dans ce qu'on ne décode pas (CLI-1, CLI-D1).
- **`exec` et kubeconfig** : chemins froids, tampons loués là où il faut ; rien à gagner.
- **Le corps d'un 404 ou d'une suppression n'est pas lu** : cela coûte un `RST_STREAM`, moins qu'une lecture.

## Couverture

| Fichier | Lignes | Lu | Constats |
|---|--:|---|---|
| `KubernetesApi.cs` | 623 | oui | CLI-3, 4, 5, 12, 14 |
| `KubernetesApi.Verbs.cs` | 638 | oui | CLI-9, 11, 14 |
| `KubernetesApi.Watch.cs` | 193 | oui | CLI-7, 8 |
| `KubernetesApi.Informers.cs` | 89 | oui | aucun |
| `KubernetesApi.Optimistic.cs` | 185 | oui | voir lot 2 (`MergePatch`) |
| `KubernetesApi.Exec.cs` | 268 | oui | aucun |
| `KubernetesApiOptions.cs` | 213 | oui | CLI-D2 |
| `KubernetesApiException.cs` | 89 | oui | aucun |
| `KubernetesException.cs` | 75 | oui | aucun |
| `KubernetesSerializationException.cs` | 25 | oui | aucun |
| `KubernetesList.cs` | 121 | oui | aucun |
| `KubernetesResources.cs` | 23 | oui | CLI-D4 |
| `KubernetesResourceAttribute.cs` | 29 | oui | aucun |
| `CustomResource.cs` | 178 | oui | CLI-14 |
| `IKubernetesObject.cs` | 19 | oui | aucun |
| `IKubernetesResource.cs` | 21 | oui | aucun |
| `Kubeconfig.cs` | 330 | oui | aucun |
| `RequestOptions.cs` | 121 | oui | aucun |
| `ResourceDescriptor.cs` | 92 | oui | aucun |
| `ResourceKey.cs` | 27 | oui | CLI-14 |
| `ResourceScope.cs` | 25 | oui | aucun |
| `WriterAttributes.cs` | 46 | oui | aucun |
| `Internal/Backoff.cs` | 11 | oui | aucun |
| `Internal/Connections.cs` | 140 | oui | CLI-2, HOS-6 (lot 06) |
| `Internal/JsonBodyContent.cs` | 80 | oui | CLI-14 |
| `Internal/JsonCodec.cs` | 68 | oui | aucun |
| `Internal/LargeParsers.cs` | 53 | oui | CLI-10 |
| `Internal/PooledBufferWriter.cs` | 72 | oui | aucun |
| `Internal/RequestUri.cs` | 138 | oui | CLI-4 |
| `Internal/TokenBucket.cs` | 46 | oui | CLI-3 |
| `Internal/UntypedList.cs` | 85 | oui | aucun (page relue objet par objet, seulement si l'un d'eux ne se lit pas) |
| `Internal/WebSocketUpgrade.cs` | 80 | oui | aucun |
| `Authentication/ExecCredential.cs` | 83 | oui | aucun |
| `Authentication/ExecCredentialSource.cs` | 233 | oui | CLI-D3 |
| `Authentication/FileTokenSource.cs` | 83 | oui | aucun |
| `Authentication/IAccessTokenSource.cs` | 32 | oui | aucun |
| `Authentication/Impersonation.cs` | 67 | oui | aucun |
| `Authentication/StaticTokenSource.cs` | 23 | oui | aucun |
| `Diagnostics/IKubernetesLog.cs` | 74 | oui | aucun |
| `Diagnostics/KubernetesLog.cs` | 278 | oui | aucun |
| `Diagnostics/KubernetesTelemetry.cs` | 83 | oui | aucun |
| `Informers/DesiredStateCache.cs` | 196 | oui | aucun |
| `Informers/InformerCore.cs` | 771 | oui | CLI-1, 13, 14 |
| `Informers/InformerOptions.cs` | 59 | oui | aucun |
| `Informers/ResourceChange.cs` | 126 | oui | aucun |
| `Informers/ResourceIndex.cs` | 78 | oui | CLI-13 |
| `Informers/ResourceInformer.cs` | 295 | oui | aucun |
| `Watch/WatchEnvelope.cs` | 167 | oui | aucun |
| `Watch/WatchEvent.cs` | 107 | oui | aucun |

Les commentaires de documentation XML ont été écartés de la lecture ; tout le code a été lu.
