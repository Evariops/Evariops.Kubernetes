# Lot 06 : Hosting et Testing

> **Hosting** est sain sur ses chemins propres : son code pèse 71 Kio des 17,4 Mio du binaire et rien n'y est quadratique. Ce qui compte :
> le premier démarrage dort environ 2 s pour une CRD que l'API sert en 25 à 43 ms (HOS-1), un certificat inutilisable laisse le pod « Ready »
> (HOS-2), une admission mutante est quadratique en nombre de membres (HOS-3).
> **Testing** est juste, mais son faux serveur clone tout, balaie tout et resérialise par watch. À moins de quelques centaines d'objets, cela
> ne se voit pas : la suite du dépôt dure 20 s avant et après mon prototype. À 10 000 objets, une liste vide coûte 0,8 ms, et une suppression 20 ms avec `GarbageCollection`.
> Un prototype (états immuables, octets en cache, rangement par ressource) passe les 496 tests et divise lectures, listes et diffusion aux watches par 3 à 42 (pas la GC, ni l'apply).

Conditions : 4 cœurs partagés avec d'autres agents. Les octets sont déterministes ; les temps valent par leurs **rapports**. JIT .NET 11, sauf
mention AOT. « Prototype » : une copie modifiée hors du dépôt ; rien n'a changé dans `src/`.

## Constats : Hosting

### HOS-1 — Le premier démarrage dort environ 2 s pour une CRD servie en 25 à 43 ms

> **Corrigé depuis** : comme proposé. L'apply réussi n'est plus un échec, le nouveau leader est réveillé aussitôt, `AddInformer` d'une CRD installée attend la porte, et l'installeur interroge lui-même la nouvelle ressource jusqu'à ce qu'elle réponde (huit essais, 1,3 s au plus) avant d'ouvrir. Même mesure, 10 essais alternés : CRD absente, médiane 2 234 ms (1 967 à 2 943) → 381 ms (360 à 422) ; CRD déjà là, 192 → 179 ms. Seul le leader applique toujours. Tests : `CrdInstallerTests`, `An_informer_of_an_installed_crd_waits_for_it`.
- **Où** : `src/Evariops.Kubernetes/Operators/CrdInstaller.cs:20` (500 ms), `:89-154` (boucle), `:222-226` (doublement) ;
  `src/Evariops.Kubernetes.Hosting/Operator.cs:347-354` (`AddInformer` ignore le `SchemaGate`)
- **Gravité** : moyenne     **Chemin** : froid (première installation de la CRD), mais c'est le « ~2,7 s » de `docs/performance.md:49`
- **Preuve** : mesuré, `AotOperator` publié en AOT, vrai kube-apiserver v1.38.0 local, sonde toutes les 5 ms

  | Jusqu'à `/readyz` = 200 | Mesures |
  |---|---|
  | CRD absente, première série | 1 718, 2 099, 2 214, 2 381, 3 095 ms |
  | CRD déjà là (redémarrage), première série | **204, 206, 250 ms** |
  | CRD absente, code actuel, 8 essais alternés avec le prototype | médiane **2 042 ms** (1 581 à 2 408) |
  | CRD absente, prototype | médiane **490 ms** (304 à 571, et un à 1 456) : **×4,2** |
  | CRD déjà là, code actuel, dans la même série | 268, 304, 308 ms |
  | Plancher du serveur : `POST` de la CRD → premier `LIST` en 200 | 25, 26, 26, 43 ms |

- **Coût actuel**, lu dans le journal d'un démarrage de 3,1 s :

  | Instant | Ce qui se passe |
  |--:|---|
  | 0,19 s | l'installeur ne mène pas encore, voit la CRD absente, s'endort **500 ms** |
  | 0,19 s | le bail est pris **3 ms plus tard** ; rien ne réveille l'installeur |
  | 0,71 s | il applique, relit aussitôt : « not established yet » ; `failures` vaut déjà 1, il dort **1 s** |
  | 1,71 s | la porte s'ouvre ; d'après le plancher, la CRD était servie depuis environ 1 s |
  | 0,19 à 3,1 s | l'informer d'`AddInformer<Greeting>` n'attend pas la porte : 404 en boucle, repli 40, 71, 186, 1 495 ms ; il tombe enfin sur un 429 `Retry-After: 1` et dort encore 1 s |

- **Proposition** (prototype compilé et mesuré) :
  ```csharp
  if (done) { applied = true; appliedTerm = term; failures = 0; }          // l'apply réussi n'est pas un échec
  ...
  TimeSpan pause = applied ? TimeSpan.FromMilliseconds(Math.Min(20 << Math.Min(failures++, 6), 1000)) : Delay(failures++);
  // sans leadership : réveillé par lui
  await Task.WhenAny(Task.Delay(pause, _time, wake.Token), _leadership.WaitForLeadershipAsync(wake.Token));
  ```
  et `AddInformer<T>` d'une CRD installée attend `installer.Gate`, comme `AddController`.
  **Piège mesuré** : l'une des premières requêtes vers une CRD neuve reçoit souvent un 429 `Retry-After: 1`, même longtemps après `Established` (vu
  2,7 s après l'apply) ; le client dort alors 1 s, avec raison. Attendre 100 ms avant d'ouvrir la porte n'y change rien (2 essais sur 7 touchés).
  Le prototype fait donc lui-même un `LIST limit=1` avec `retryThrottled: false`, déjà offert par `KubernetesApi.SendAsync`, et le refait
  toutes les 10 ms. Il reste 1 essai sur 8 où le watch reçoit son propre 429 juste après.
  Suite `Evariops.Kubernetes.Tests` avec ce prototype : 496 tests, 0 échec, 3 ignorés, comme avant. Garantie à garder : seul le leader applique.

### HOS-2 — [BUG] Un certificat de webhook absent ou invalide laisse le pod « Ready »

> **Corrigé depuis** : par la sonde plutôt que par un échec au démarrage, pour qu'un opérateur qui émet son propre certificat puisse démarrer : `/readyz` porte une ligne `serving-certificate`, `Unhealthy` avec la raison tant que le certificat ne s'ouvre pas. La raison est écrite une fois dans le journal, et le pod devient prêt sans redémarrage dès que le Secret est bon. Test : `Without_a_certificate_that_opens_the_pod_is_not_ready_says_why_and_serves_as_soon_as_it_has_one`.
- **Où** : `src/Evariops.Kubernetes.Hosting/Webhooks.cs:217` (singleton paresseux), `:223-230` (résolu dans `OnConnection`)
- **Gravité** : moyenne (rare, mais avec `failurePolicy: Fail` les écritures sont refusées pendant que le déploiement avance)     **Chemin** : froid
- **Preuve** : reproduit avec `AotOperator` en AOT

  | `WEBHOOK_CERT_DIR` | `/readyz` | Poignées de main | Journal |
  |---|---|---|---|
  | dossier absent | **200** | 5 sur 5 coupées | **rien** au niveau warn, fail ou crit |
  | clé d'un autre certificat | **200** | coupées | une exception de Kestrel par connexion |
  | valide | 200 | la première 22 à 42 ms, les suivantes 1,5 à 5,5 ms | |

- **Coût actuel** : `MountedCertificate.Open` ne s'exécute qu'à la première connexion. L'échec n'est pas mémorisé : il est refait à chaque
  poignée. La première admission paie lecture, PEM, PKCS#12 et chaîne, soit 20 à 40 ms. Un Secret manquant bloque d'ordinaire le montage par
  le kubelet ; le cas réaliste est donc un mauvais chemin ou une paire incohérente.
- **Proposition** : ouvrir au démarrage, et compter le certificat dans la readiness :
  ```csharp
  services.AddSingleton(_ => MountedCertificate.Open(directory, options));
  services.AddHostedService(sp => new CertificateWarmup(sp));   // résout dans StartAsync : un échec arrête le démarrage, et se lit
  ```
  Avec cert-manager, le Secret peut arriver après le pod. Si l'on préfère attendre à échouer, une sonde `serving-certificate: Unhealthy` suffit.
  `docs/runtime.md:162` dit le certificat « read again at each TLS handshake » : le code lit une référence à chaque poignée et relit le volume
  sur événement ou par scrutation. Le code est le bon choix ; c'est la phrase qui est à corriger.

### HOS-3 — Une admission mutante est quadratique en nombre de membres d'un objet
- **Où** : `src/Evariops.Kubernetes/Admission/AdmissionHandler.cs:284-324` (`Diff` appelle `Has`, donc `TryGetProperty`, par membre) ;
  atteint par `src/Evariops.Kubernetes.Hosting/Webhooks.cs:79`. Complète COO-3 (lot 04), qui traite les octets.
- **Gravité** : moyenne     **Chemin** : chaud (chaque revue mutante)
- **Preuve** : mesuré, revues de même taille (48 Ko), seul le nombre d'annotations change

  | Annotations | Validation | Mutation (une étiquette ajoutée) |
  |--:|--:|--:|
  | 1 | 88 µs | 469 µs, 1,31 Mo |
  | 160 | 77 µs | 771 µs |
  | 320 | 95 µs | 1 743 µs |
  | 640 | 142 µs | **5 447 µs**, 1,80 Mo |

- **Coût actuel** : au-delà de 160 membres, doubler les membres multiplie le temps par 2 à 3. Un pod ordinaire (moins de 20 membres par objet)
  n'est pas touché ; une ConfigMap ou une ressource à grande table l'est. Une revue de 3 Mio, acceptée (`Webhooks.cs:40`), en ferait un point chaud.
- **Proposition** : `before` et `after` sortent du même sérialiseur, donc dans le même ordre. Avancer deux énumérateurs ensemble et ne chercher
  par nom qu'en cas d'écart :
  ```csharp
  var olds = before.EnumerateObject().GetEnumerator(); bool has = olds.MoveNext();
  foreach (SimdJsonProperty p in after.EnumerateObject())
  {
      bool aligned = has && olds.Current.Utf8Name.SequenceEqual(p.Utf8Name);
      bool known = aligned ? !MergePatch.IsAbsent(old = olds.Current.Value) : Has(before, p.Utf8Name, out old);
      if (aligned) has = olds.MoveNext();
      ...
  ```
  Même principe pour la boucle des retraits. Non prototypé. `StoredList` et `MergePatch.Equivalent` ne sont pas en cause ici : ils sont du lot 04.

### HOS-4 — Le corps d'une revue est copié en doublant, puis recopié : jusqu'à 64 % des octets d'une petite validation

> **Corrigé depuis** : le corps est lu dans un tableau loué à la longueur annoncée (64 Kio au plus d'avance, puis en doublant), et refusé sans être lu quand il annonce plus de 3 Mio. Avec COO-3, par la même sonde, webhook complet : validation d'une revue de 1,1 Ko 27 640 → 7 032 B, mutation 57 264 → 10 880 B ; mutation d'une revue de 50 Ko 2 059 344 → 329 016 B.
- **Où** : `src/Evariops.Kubernetes.Hosting/Webhooks.cs:112-129`
- **Gravité** : moyenne     **Chemin** : chaud (chaque revue)
- **Preuve** : mesuré, `AnswerAsync` complet par le `RequestDelegate` de la route, `HttpContext` compris

  | Revue | Validation complète | dont lecture actuelle | Lecture `ArrayPool` à `Content-Length` |
  |--:|--:|--:|--:|
  | 1 133 o | 27 640 o | **17 736 o**, 2,46 µs | 40 o, 0,10 µs |
  | 10 181 o | 126 256 o | **51 384 o**, 8,13 µs | 40 o, 0,14 µs |
  | 50 114 o | 561 456 o | **238 824 o**, 74 µs | 40 o, 2,2 µs |

- **Coût actuel** : `ArrayBufferWriter(4096)`, puis `GetMemory(8192)` qui force un agrandissement dès la première lecture, puis `ToArray()`.
  Au-delà de 85 Ko, les tampons vont au LOH. Le `Content-Length` que le serveur d'API envoie n'est pas consulté.
- **Proposition** :
  ```csharp
  if (request.ContentLength is > MaxReviewBytes) return 413;                 // sans rien lire
  byte[] rented = ArrayPool<byte>.Shared.Rent((int)(request.ContentLength ?? 8192) + 1);
  try { /* ReadAsync jusqu'à 0, en agrandissant si la longueur manquait */ await answer(rented.AsMemory(0, length), log, ct); }
  finally { ArrayPool<byte>.Shared.Return(rented); }
  ```
  Sûr : `AdmissionHandler.Read` lit le tampon avant son premier `await`, et `RawJson` en copie ce qu'il garde. Garder le contrôle de taille
  pendant la lecture, pour un corps sans longueur annoncée. Au passage, poser `Response.ContentLength = review.Length` évite le mode `chunked` (lecture).

### HOS-5 — [BUG] Le niveau de journal par catégorie est ignoré, et chaque message désactivé paie un hachage

> **Corrigé depuis** : `IKubernetesLog.IsEnabled(level, category)`, une méthode par défaut qui ne casse aucune implémentation, est ce que `KubernetesLog` interroge. Le hachage par message désactivé reste. Test : `A_category_has_its_own_level`.
- **Où** : `src/Evariops.Kubernetes.Hosting/Logging.cs:25` (`IsEnabled` interroge toujours `"Evariops.Kubernetes"`), `:43` (`GetOrAdd`) ;
  origine : `src/Evariops.Kubernetes.Client/Diagnostics/IKubernetesLog.cs:36` (`IsEnabled` n'a pas de catégorie)
- **Gravité** : moyenne (correction), basse (coût)     **Chemin** : chaud (chaque message de niveau désactivé)
- **Preuve** : reproduit et mesuré. Filtre `"Evariops.Kubernetes.Operators": Debug`, minimum `Information` :
  `ILogger.IsEnabled(Debug)` de la catégorie répond **True**, `KubernetesLog.IsEnabled(Debug)` répond **False**, et la ligne de debug n'est jamais
  écrite. Coût : 32,4 ns par `IsEnabled` contre 8,8 ns par un champ ; 38 ns par `log.Debug($"…")` désactivé.
- **Coût actuel** : un utilisateur qui active le debug d'une seule catégorie ne voit rien. À l'inverse, si la racine est en debug et la catégorie
  en warning, le message est formaté puis jeté par `Write` (lecture).
- **Proposition** : une méthode d'interface à implémentation par défaut, donc sans rupture :
  ```csharp
  bool IsEnabled(KubernetesLogLevel level, string category) => IsEnabled(level);   // IKubernetesLog
  ```
  `KubernetesLog`, qui connaît sa catégorie, l'appelle ; `LoggerKubernetesLog` garde l'`ILogger` racine dans un champ.

### HOS-6 — `new WebProxy(...)` embarque tout le moteur d'expressions régulières : 6 à 7 % de chaque binaire AOT

> **Corrigé depuis** : `OneProxy`, dans `Connections.cs` ; `WebProxy` et `Regex` sont interdits par `src/BannedSymbols.txt`. Il a aussi corrigé un défaut : sur .NET 10, `WebProxy` ignorait le nom et le mot de passe écrits dans l'URL du proxy. Test : `HandlerTests`.
- **Où** : `src/Evariops.Kubernetes.Client/Internal/Connections.cs:107` (lot 01 ; trouvé par l'analyse de taille demandée à ce lot)
- **Gravité** : moyenne     **Chemin** : froid (taille d'image, pages chargées)
- **Preuve** : mesuré, publications AOT net11.0 linux-x64, avant et après la seule substitution

  | Binaire | Aujourd'hui | Sans `WebProxy` | Écart |
  |---|--:|--:|--:|
  | `AotAgent` | 12 702 136 o | 11 816 552 o | **−885 584 o (−7,0 %)** |
  | `AotOperator` | 18 210 704 o | 17 127 232 o | **−1 083 472 o (−5,9 %)** |

  Les symboles `System.Text.RegularExpressions` passent de 4 844 à 0 dans l'agent, et à 98 dans l'opérateur (ASP.NET Core).
- **Coût actuel** : `WebProxy` porte une liste d'exclusion en `Regex`, que la bibliothèque n'utilise jamais.
- **Proposition** : un `IWebProxy` de vingt lignes, `internal sealed class OneProxy(Uri address)` : `GetProxy` rend l'adresse, `IsBypassed` rend
  `false`, `Credentials` vient de l'`UserInfo` de l'URL, comme `WebProxy` le fait. À couvrir par un test de proxy authentifié. Ajouter `Regex` au contrôle
  de taille (`tools/aot/check.sh`) éviterait son retour. `docs/performance.md:47-48` annonce 16,7 et 17,0 Mio ; `tools/aot/sizes.txt` dit 17,1 et 17,4.

### HOS-7 — Sous l'hôte, une passe qui ne fait rien n'alloue plus 0 octet mais 160
- **Où** : `src/Evariops.Kubernetes.Hosting/Logging.cs:40-41`, appelé par `src/Evariops.Kubernetes/Operators/EntityRuntime.cs:398` à chaque passe
- **Gravité** : basse     **Chemin** : chaud (par passe)
- **Preuve** : mesuré : 160 o et 0,21 µs avec la console par défaut (qui n'affiche pas les portées) ; 88 o sans aucun fournisseur ; 0 avec
  `NullKubernetesLog`. `docs/performance.md:18` dit 0 B « engine only » : c'est exact, mais ce n'est pas ce que voit un opérateur hébergé.
- **Proposition** : une option `ObjectScopes` (vraie par défaut) qui rend `null` ; ou, au minimum, une ligne « sous Hosting : 160 B » dans le tableau.
  Réutiliser un `ObjectScope` par worker est tentant mais risqué : un fournisseur asynchrone peut le garder après la passe.

### HOS-8 — `UseDrain` ajoute une machine à états à chaque requête, sondes comprises
- **Où** : `src/Evariops.Kubernetes.Hosting/Drain.cs:59-84`
- **Gravité** : basse     **Chemin** : chaud (par requête)
- **Preuve** : mesuré : +100 o par requête asynchrone (196 contre 96), 0 o et 60 ns quand la suite est synchrone
- **Proposition** : sortir le cas exempté de la méthode `async` : `if (exempt) return next(context); return CountedAsync(...)`. Les sondes et le
  `preStop` n'ont alors plus rien à payer. Pour les autres, le `finally` du compteur exige la machine à états : à garder.

### HOS-9 — Un premier échec de la sonde de l'API est retenu 10 s
- **Où** : `src/Evariops.Kubernetes/Operators/Probes.cs:143-204` (`_askedAt` posé aussi sur échec, patience de 800 ms)
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : lecture. Non observé dans la soixantaine de démarrages mesurés : l'API locale répond toujours à temps.
- **Coût actuel** : une première réponse à plus de 800 ms (API froide, premier TLS) repousse la readiness de 10 s au plus.
- **Proposition** : tant que `_reached` est faux, retenir un échec 1 s et non `cacheFor`. Le cache long protège l'API une fois l'opérateur prêt.

### HOS-10 — Petites dépenses froides
- **Gravité** : basse     **Chemin** : froid     **Preuve** : mesuré pour les sondes, lecture pour le reste
- `OperatorEndpoints.cs:123-162` : `/readyz` alloue environ 4,2 Ko pour 5 sondes (`StringBuilder`, `List<IProbe>`, descriptions), 7 µs toutes les 10 s.
- `OperatorEndpoints.cs:180-187` : le verbe `drain` construit tout l'hôte avant de regarder ses arguments. Le traiter avant `builder.Build()`
  raccourcirait le `preStop`.
- `Webhooks.cs:225-229` : une résolution de service et un `SslServerAuthenticationOptions` par connexion ; négligeable devant 1,5 à 5 ms de TLS.

## Constats : Testing

### Courbe de passage à l'échelle (faux serveur d'aujourd'hui, client réel compris)

Pods de deux conteneurs, dix namespaces. Temps par opération, en µs ; octets à 10 000 objets.

| Opération | N = 100 | N = 1 000 | N = 10 000 | Octets | Forme |
|---|--:|--:|--:|--:|---|
| create | 213 | 165 | 346 | 97 Ko | plate |
| get | 63 | 76 | 67 | 27 Ko | plate |
| get, 404 | 12 | 8 | 11 | 5 Ko | plate |
| list d'un type **vide** | 14 | 46 | **786** | 5 Ko | O(monde) |
| list `metadata.name=x` dans un namespace | 66 | 130 | **1 951** | 132 Ko | O(monde) |
| list entière, pages de 100 | 4 090 | 49 685 | **591 509** | 276 Mo | 41 à 59 µs et 28 Ko par objet |
| merge patch | 210 | 202 | 205 | 139 Ko | plate |
| apply, un champ changé | 464 | 452 | 478 | 310 Ko | plate |
| apply, rien ne change | 415 | 383 | 392 | 262 Ko | plate |
| merge patch, 10 watches ouverts | 680 | 1 009 | 955 | 454 Ko | +27 Ko par watch |
| merge patch, 50 watches ouverts | 3 140 | 2 981 | **3 323** | 1,5 Mo | O(watches) |
| delete | 49 | 48 | 76 | 33 Ko | plate |
| delete, `GarbageCollection` | 71 | 465 | **19 420** | 692 Ko | O(monde) |
| mémoire retenue | 3,3 Mo | 32,8 Mo | **328,7 Mo** | | 33,7 Ko par objet |

Deux points situent l'enjeu. La suite `Evariops.Kubernetes.Tests` dure 20,1 s avec le code actuel et 20,5 s avec le prototype (CPU : 26,8 puis
24,4 s) : elle attend, elle ne calcule pas. Et `new FakeApiServer()` coûte 5,4 µs et 8,6 Ko : un serveur par test est le bon usage.
Les constats qui suivent ne valent donc que pour des tests de volume, ce qu'un opérateur de milliers d'objets doit pouvoir écrire.

### TST-1 — [BUG] Une liste paginée perd ou répète des objets quand un namespace en préfixe un autre

> **Corrigé depuis** : les objets sont dans l'ordre d'etcd, par `namespace/nom`. Même résultat qu'un vrai API server 1.38.0, pour des pages de 1, 2, 3 et 500. Test : `Every_object_is_on_one_page_when_a_namespace_starts_as_another`.
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.Handlers.cs:124-128` (compare `ns + "/" + name`), contre l'ordre de
  `src/Evariops.Kubernetes.Testing/FakeTypes.cs:170-182` (namespace, puis nom)
- **Gravité** : moyenne (résultat faux ; demande un `Limit` explicite ou plus d'objets qu'une page, 500 par défaut)     **Chemin** : tiède
- **Preuve** : reproduit : 4 ConfigMaps dans `shop`, `shop-staging`, `shop1`, lues par `ListAllAsync(null)`

  | `Limit` | Objets rendus |
  |--:|---|
  | aucun | 4 : `shop/z shop-staging/a shop-staging/b shop1/c` |
  | 1 | **2** : `shop/z shop1/c` |
  | 2 | **6** : `shop/z` trois fois |
  | 3 | **5** : `shop/z` deux fois |

- **Cause** : `-` (0x2D) précède `/` (0x2F). Le jeton `shop/z` est donc plus grand que `shop-staging/a`, que l'itération place pourtant après.
- **Proposition** : comparer des `StoreKey`, dans l'ordre même de l'itération : `if (after is { } a && key.CompareTo(a) <= 0) continue;`, avec un jeton qui
  porte namespace et nom. Pour être fidèle à etcd, qui trie les chemins, faire passer `StoreKey.CompareTo` à l'ordre de `ns + "/" + name`.
  À couvrir par un test de pagination à namespaces préfixes.

### TST-2 — Chaque liste, chaque page et chaque watch initial balaient tous les objets de tous les types, et les clonent
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.cs:30` (un seul `SortedDictionary`), `:250-265` (`Count<T>`) ;
  `FakeApiServer.Handlers.cs:118-143` (balayage, `string` par objet, `DeepClone`) ; `FakeApiServer.Watch.cs:145` ;
  `FakeApiServer.cs:333-341` (`ToJsonString`, puis `GetBytes`)
- **Gravité** : haute (par la complexité, à des milliers d'objets ; nulle sur une petite suite)     **Chemin** : chaud
- **Preuve** : mesuré (courbe). Prototype à N = 10 000, même lot de mesures :

  | Opération | Aujourd'hui | Prototype | Rapport |
  |---|--:|--:|--:|
  | get | 67 µs, 27,3 Ko | 16,7 µs, 8,5 Ko | ×4,0 |
  | list d'un type vide | 786 µs | 18,5 µs | **×42** |
  | list `metadata.name=x` | 1 951 µs | 632 µs | ×3,1 |
  | list entière, pages de 100 | 592 ms, 276 Mo | 152 ms, 127 Mo | **×3,9** |

- **Proposition** : (1) un magasin par ressource, trié : une page commence par une recherche dichotomique et s'arrête au namespace suivant ;
  (2) **un état rangé n'est plus jamais modifié**, ses octets UTF-8 sont calculés une fois et servis à GET, LIST et WATCH.
  Deux endroits modifient aujourd'hui un état en place et doivent copier d'abord : `Delete` (`FakeApiServer.Handlers.cs:846-862`) et `CollectLocked`
  (`:740-775`). Le prototype tient en un fichier de 90 lignes et une quinzaine de retouches ; 496 tests, 0 échec, 3 ignorés, comme avant.

### TST-3 — Une écriture clone l'objet deux fois pour l'historique, puis le clone et le resérialise pour chaque watch, sous le verrou global
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.Watch.cs:86-95` (`Emit`), `:289-300` (`Send`)
- **Gravité** : haute (par la complexité, O(watches))     **Chemin** : chaud (chaque écriture)
- **Preuve** : mesuré à N = 10 000 :

  | Merge patch | Aujourd'hui | Prototype |
  |---|--:|--:|
  | 1 watch | 307 µs, 215 Ko | 226 µs, 145 Ko |
  | 10 watches | 955 µs, 454 Ko | 255 µs, 164 Ko |
  | 50 watches | **3 323 µs, 1 539 Ko** | **280 µs, 245 Ko** (×12) |

- **Proposition** : celle de TST-2. L'historique garde des références, l'événement copie les octets en cache. Reste possible : partager aussi la ligne
  complète entre watches. Le verrou global est à garder : il donne l'ordre total des versions, et n'est plus tenu longtemps.

### TST-4 — Avec `GarbageCollection`, chaque suppression relit deux fois le monde
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.Handlers.cs:712-732`, rappelé récursivement `:774`
- **Gravité** : haute (par la complexité : O(N) par suppression, O(N²) pour un namespace)     **Chemin** : tiède
- **Preuve** : mesuré : 71 µs, 465 µs, 19 420 µs pour 100, 1 000 et 10 000 objets. Vider 10 000 objets un à un demanderait plus d'une minute
  (extrapolé). Le prototype ne corrige pas ce point (9,7 ms).
- **Proposition** : deux index tenus par `_objects` : `uid → clé` (remplace le `HashSet` des vivants) et `uid du propriétaire → clés des dépendants`.
  Une suppression ne coûte plus que ses dépendants. L'option est éteinte par défaut.

### TST-5 — L'historique des changements n'est jamais borné
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.Watch.cs:12`, `:90`, `:172` (reprise : balayage linéaire)
- **Gravité** : moyenne     **Chemin** : tiède
- **Preuve** : mesuré : 10 000 écritures d'**un** petit ConfigMap retiennent **64,1 Mo** (6,4 Ko par écriture) ; 3,5 Mo après `Compact()`
- **Coût actuel** : un test d'endurance grossit sans fin. La reprise d'un watch lit tout l'historique : 92 µs à 10 000 objets.
- **Proposition** : borner, par exemple aux 10 000 derniers changements, avec avance de `_compacted` : c'est ce que fait un vrai serveur, et le client
  sait relister sur un 410. L'historique est trié par version : dichotomie pour la reprise. Le partage d'états de TST-2 en retire déjà l'essentiel.

### TST-6 — `MergePatch` clone à chaque niveau ce qu'il vient de détacher
- **Où** : `src/Evariops.Kubernetes.Testing/Internal/JsonOps.cs:35-56` (`current?.DeepClone()` après `result.Remove`)
- **Gravité** : moyenne     **Chemin** : chaud (chaque merge patch)
- **Preuve** : mesuré, résultats comparés égaux ; clone de tête compris

  | Profondeur | Aujourd'hui | Sans le clone |
  |--:|--:|--:|
  | 3 | 6,7 µs, 5 152 o | 3,4 µs, 2 368 o |
  | 10 | 47,9 µs, 36 792 o | 10,5 µs, 6 904 o |
  | 30 | 490 µs, 287 Ko | 44 µs, 20 Ko |

- **Proposition** : `result.Remove(k); if (v is not null) result[k] = MergePatch(current, v);` : retiré, `current` n'a plus de parent et se rattache
  tel quel. Une ligne, sans risque. `Ownership.Merge` (`Ownership.cs:265-281`) a le même défaut (`present.DeepClone()`, puis reclone des membres ; lecture).

### TST-7 — Un apply sans changement alloue 262 Ko, dont les trois quarts en ensembles de champs
- **Où** : `src/Evariops.Kubernetes.Testing/Internal/Ownership.cs:149-186` (`Apply`), `:342-366` (`Prune`) ; `Internal/MergeSchema.cs:147-166` (`ElementOf`)
- **Gravité** : moyenne     **Chemin** : chaud (un apply par passe chez l'utilisateur)
- **Preuve** : mesuré par étape, pod rangé de 2 066 octets : `Ownership.Read` 13,2 Ko, `FieldSet.Of` 13,9 Ko, lecture et `Apply` 196 Ko et 235 µs
- **Coût actuel** : `Prune` recalcule cinq ensembles complets et recopie l'objet trois fois ; `ElementOf` retrie ses clés et passe par un `StringBuilder`
  à chaque appel (376 o), plusieurs fois par élément dans `MergeItems` (`:287-336`).
- **Proposition** : clés triées une fois par schéma, éléments calculés une fois par liste, aucune recopie quand l'ensemble à retirer est vide.
  Prototype : 496 tests, 0 échec, `ElementOf` 376 → 160 o, mais l'apply ne passe que de 196 à **169 Ko (−14 %)**, sans gain de temps mesurable.
  Aller plus loin demande de refaire `FieldSet` (nœuds en tableaux triés), en gardant à la lettre les opérations de structured-merge-diff, que le
  commentaire de `Prune` défend avec raison. Je ne propose pas de raccourci : aux bords, il divergerait du vrai serveur.

### TST-8 — Le strategic merge d'une liste est quadratique
- **Où** : `src/Evariops.Kubernetes.Testing/Internal/StrategicMerge.cs:219`, `:237` (`[.. order]` recopié **à chaque tour**), `:251`, `:259`, `:269`, `:295` (`IndexOf`)
- **Gravité** : basse (les listes de Kubernetes dépassent rarement la centaine)     **Chemin** : tiède
- **Preuve** : mesuré, patch nommant toutes les variables d'un conteneur : 10 → 0,58 ms ; 100 → 3,7 ms ; 1 000 → **171 ms** (×46 pour ×10).
  La part de chaque ligne n'est pas isolée (lecture).
- **Proposition** : un `Dictionary<string, int>` clé de fusion → position pour `merged`, `stored` et `order` ; un `HashSet` par référence pour
  `ofPatch.Contains` ; sortir `[.. order]` de la boucle.

### TST-9 — [BUG] Un sélecteur de labels mal formé lève une exception .NET au lieu d'un 400

> **Corrigé depuis** : 400 `BadRequest`, virgule finale comprise, comme le vrai API server 1.38.0. Test : `A_malformed_label_selector_is_a_bad_request`.
- **Où** : `src/Evariops.Kubernetes.Testing/Internal/Selectors.cs:32-34` ; `src/Evariops.Kubernetes.Testing/FakeApiServer.Handlers.cs:48` (n'attrape que `JsonException`)
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : reproduit par `ListAsync` : `"a=b, "` → `IndexOutOfRangeException` ; `"a in b"` et `"=x"` → `FormatException`
- **Coût actuel** : le code de l'utilisateur, qui attend une `KubernetesApiException`, est testé contre un comportement qui n'existe pas.
- **Proposition** : `if (i >= text.Length) break;` après `SkipSpaces`, et `catch (FormatException e)` → `StatusResult(BadRequest, …)`.

### TST-10 — [BUG] Sous concurrence, une requête peut consommer la faute destinée à une autre

> **Corrigé depuis** : la faute est regardée et prise sous le verrou. Test : `A_fault_is_taken_by_a_request_it_matches_and_no_other` (20 000 tours).
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.cs:282-285` (`TryPeek`, puis `TryDequeue`, sans verrou)
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : reproduit : trois GET simultanés, une faute pour GET puis une pour DELETE : dans **14 tours sur 3 000**, un GET a pris celle du DELETE
- **Proposition** : faire les deux sous `_lock`, déjà pris quelques lignes plus haut. Un test instable de moins chez l'utilisateur.

### TST-11 — `ManualTimeProvider` est quadratique en nombre de minuteries
- **Où** : `src/Evariops.Kubernetes.Testing/ManualTimeProvider.cs:73-104` (minimum cherché à chaque tir), `:134` (`Remove` linéaire à chaque armement)
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : mesuré, armer puis tout échoir : 1 000 → 2 et 4,6 ms ; 10 000 → **345 et 407 ms**. Un test arme quelques dizaines de minuteries.
- **Proposition** : un `SortedSet<ManualTimer>` par `(Due, Sequence)`, `Contains` et `Remove` en O(log n), même ordre de tir. À faire seulement si
  des tests de volume l'exigent.

### TST-12 — Attentes par scrutation
- **Où** : `src/Evariops.Kubernetes.Testing/ReconcileDriver.cs:55-63` (5 ms) ; `src/Evariops.Kubernetes.Testing/Cluster.cs:13`, `:46`, `:104` (500 ms), `:229-243` (évictions en série)
- **Gravité** : basse     **Chemin** : tiède (durée des tests)
- **Preuve** : mesuré pour le premier : 1,0 à 2,0 ms par passe avec `RunUntilIdleAsync(server)`, contre 0,002 ms sans attente. Après une écriture,
  `SettleAsync` prend 0,5 à 0,6 ms et le cache est à jour en 0,3 à 0,4 ms : je m'attendais à 5 ms perdues par passe, **c'est faux**. Lecture pour `Cluster`.
- **Proposition** : `ClusterWaits` gagnerait en moyenne 250 ms par attente avec un watch `fieldSelector=metadata.name=…`, ou un premier intervalle
  de 50 ms qui double. `SettleAsync` peut rester tel quel.

### TST-13 — `Writes` et `Accesses` recopient toute la liste à chaque lecture
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.cs:59-83`, `:278`
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : mesuré : 35 µs et 80 Ko par lecture après 10 000 écritures ; quadratique dans une assertion qui scrute. Les deux listes ne sont jamais bornées.
- **Proposition** : garder la copie (elle isole l'appelant), ajouter `WriteCount` et `WritesSince(int)` pour les boucles d'attente.

### TST-14 — Miettes par requête
- **Gravité** : basse     **Chemin** : tiède     **Preuve** : lecture
- `FakeApiServer.cs:350-352` : `ResourceId` concatène trois chaînes, plusieurs fois par requête ; une clé précalculée par `ResourceDescriptor` suffit.
- `FakeApiServer.Handlers.cs:511-516` : `SameObject` clone l'objet entier pour ignorer `managedFields` ; comparer membre à membre.
- `FakeApiServer.Handlers.cs:580` : `new[] { … }` de 7 chaînes par écriture ; un `static readonly`.
- `FakeApiServer.Handlers.cs:823`, `:865` : le corps d'un DELETE est analysé deux fois.
- `FakeApiServer.Handlers.cs:60`, `:66-106` : une lecture `PartialObjectMetadata` clone l'objet entier, puis de nouveau ses métadonnées.
- `Internal/FieldSet.cs:26-39` : `Insert` repart de la racine à chaque champ ; descendre l'ensemble pendant la récursion de `Collect`.
- `BoundaryAudit.cs:54`, `:96` : le message est construit même sans violation.

## Challengé et conservé

**Hosting**
- **Lambda interne des webhooks** (`Webhooks.cs:64`, `:79`) : je la croyais allouée par requête. L'IL montre le contraire : le delegate est mis en cache dans la classe de capture (`<>9__1`, `brtrue.s`).
- **Taille AOT de Hosting** : 71 Kio de symboles, génériques compris (`AddOwn`, `RuntimePart<T>`, `InformerPart<T>`), sur 17,4 Mio. Rien à gagner ici.
- **`MountedCertificate` par poignée** : une lecture de référence ; le `SslStreamCertificateContext` partagé garde la reprise de session TLS.
- **`OperatorHost.RunAsync`** : les parties démarrent en parallèle ; aucun ordre inutile. Le temps perdu est dans HOS-1.
- **Arrêt** : 16 à 34 ms de SIGTERM à la fin du processus, mesuré. L'ordre parties, élection, libération du bail est une garantie.
- **Thread dédié à la sortie forcée** : un pool saturé ne doit pas empêcher la sortie après une perte de leadership.
- **CTS lié dans `AsLeaderAsync`** : une allocation par requête réservée au leader ; c'est ce qui la coupe à la perte du bail.
- **Compteur de drain** (`Interlocked`) : une seule ligne de cache partagée, invisible au débit d'un opérateur.
- **Client emprunté par requête** (`Impersonation.cs`) : mis en cache dans `HttpContext.Items`, connexions partagées.
- **`LoggerMessage` généré, `Neutralize`** : aucune allocation sans saut de ligne ; protège des lignes de journal forgées.
- **`InstalledCrd`, `ServedOn`, `FromThisHostOnly`** : linéaires ou capturés une fois, au démarrage.

**Testing**
- **DOM `JsonNode`** : autorisé hors chemin chaud. Le bon remède est de cacher les octets, pas de le remplacer.
- **Verrou global** : donne l'ordre total des versions, comme etcd.
- **`Advance(24 h)`** : je craignais 1 440 bookmarks par watch. Mesuré : 0,5 ms pour 1 watch, 1,4 ms pour 10. Sans objet.
- **`new FakeApiServer()`** : 5,4 µs, 8,6 Ko. Une table statique partagée ne vaut pas sa complexité.
- **`BuiltInMergeRules` en texte** : lu une fois par processus, plus petit qu'un code d'initialisation.
- **`FakeApiServer.Exec`** : `ArrayPool`, `Pipe`, sémaphore d'envoi ; correct.
- **`FakeSecretVolume`** : `rename(2)` est ce que fait le kubelet ; l'imiter est le but.
- **`FakeServiceAccount`** : clé ECDSA P-256, rapide à créer.
- **Un canal par watch** : isole un client lent, comme le vrai serveur.
- **`FakeLeadership`, `KubeApiErrors`, `TargetGuard`, `Validation`** : froids ou sans boucle.
- **`RemoveNulls`, `RemoveEmpty`** : copient les membres avant de les modifier ; nécessaire pour énumérer et modifier.

## Couverture

| Fichier | Lignes | Lu | Constats |
|---|--:|---|---|
| `src/Evariops.Kubernetes.Hosting/Drain.cs` | 165 | entier | HOS-8 |
| `src/Evariops.Kubernetes.Hosting/Impersonation.cs` | 63 | entier | aucun |
| `src/Evariops.Kubernetes.Hosting/Logging.cs` | 120 | entier | HOS-5, HOS-7 |
| `src/Evariops.Kubernetes.Hosting/Operator.cs` | 413 | entier | HOS-1 |
| `src/Evariops.Kubernetes.Hosting/OperatorEndpoints.cs` | 218 | entier | HOS-10 |
| `src/Evariops.Kubernetes.Hosting/OperatorHost.cs` | 455 | entier | HOS-1 |
| `src/Evariops.Kubernetes.Hosting/Webhooks.cs` | 235 | entier | HOS-2, HOS-3, HOS-4, HOS-10 |
| `src/Evariops.Kubernetes.Testing/BoundaryAudit.cs` | 194 | entier | TST-14 |
| `src/Evariops.Kubernetes.Testing/Cluster.cs` | 485 | entier | TST-12 |
| `src/Evariops.Kubernetes.Testing/FakeApiServer.cs` | 367 | entier | TST-2, TST-10, TST-13, TST-14 |
| `src/Evariops.Kubernetes.Testing/FakeApiServer.Exec.cs` | 410 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/FakeApiServer.Handlers.cs` | 993 | entier | TST-1, TST-2, TST-4, TST-9, TST-14 |
| `src/Evariops.Kubernetes.Testing/FakeApiServer.Watch.cs` | 391 | entier | TST-2, TST-3, TST-5 |
| `src/Evariops.Kubernetes.Testing/FakeLeadership.cs` | 120 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/FakeSecretVolume.cs` | 100 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/FakeServiceAccount.cs` | 66 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/FakeTypes.cs` | 272 | entier | TST-1 |
| `src/Evariops.Kubernetes.Testing/KubeApiErrors.cs` | 111 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/ManualTimeProvider.cs` | 197 | entier | TST-11 |
| `src/Evariops.Kubernetes.Testing/ReconcileDriver.cs` | 129 | entier | TST-12 |
| `src/Evariops.Kubernetes.Testing/TargetGuard.cs` | 177 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/Generated/BuiltInMergeRules.g.cs` | 219 | entier | aucun |
| `src/Evariops.Kubernetes.Testing/Internal/FieldSet.cs` | 345 | entier | TST-7, TST-14 |
| `src/Evariops.Kubernetes.Testing/Internal/JsonOps.cs` | 219 | entier | TST-6 |
| `src/Evariops.Kubernetes.Testing/Internal/MergeSchema.cs` | 299 | entier | TST-7 |
| `src/Evariops.Kubernetes.Testing/Internal/Ownership.cs` | 453 | entier | TST-6, TST-7 |
| `src/Evariops.Kubernetes.Testing/Internal/Selectors.cs` | 223 | entier | TST-9 |
| `src/Evariops.Kubernetes.Testing/Internal/StrategicMerge.cs` | 307 | entier | TST-8 |
| `src/Evariops.Kubernetes.Testing/Internal/Validation.cs` | 89 | entier | aucun |

29 fichiers, 7 835 lignes. Lus en plus, en tout ou partie, comme appelants ou appelés : `AdmissionHandler.cs`, `CrdInstaller.cs`, `Probes.cs`,
`EntityRuntime.cs`, `InformerCore.cs`, `LeaderElector.cs`, `MountedCertificate.cs`, `Connections.cs`, `samples/AotOperator`, `tools/aot`.
