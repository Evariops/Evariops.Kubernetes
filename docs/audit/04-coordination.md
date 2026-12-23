# Lot 04 — Coordination et périphérie

> Le lot est sain : la correction prime, et les chemins fréquents (gardes de terme, drain, sélection du certificat) sont déjà à 0 B.
> Ce qui compte vraiment, dans l'ordre : le nombre de **requêtes API** quand beaucoup d'agents demandent un certificat (COO-1, COO-2) ;
> les **65 Ko par admission mutante** (COO-3) ; un **bug** de rotation de certificat (COO-4). Un renouvellement de bail isolé ne pèse rien ;
> il ne devient un sujet qu'à des centaines de baux, et c'est alors le nombre d'écritures qui coûte, pas les octets (COO-8, COO-9).
>
> Mesures : .NET 11, Release, transport factice synchrone sauf mention. **Les octets sont reproductibles ; les temps sont indicatifs**
> (machine partagée, charge d'environ 20) : ne s'y fier que comme rapports. COO-3, COO-5 et le délai de COO-8 ont été appliqués à une copie du
> dépôt ([`prototypes/coo-3-5-8.patch`](prototypes/coo-3-5-8.patch)), sur laquelle `Evariops.Kubernetes.Tests` passe : 493 réussis, 3 ignorés. Les autres propositions ne sont pas implémentées.

## Constats

### COO-1 — `CertificateRequester` interroge l'API deux fois par seconde pendant 90 s, sans gigue ni recul
- **Où** : `src/Evariops.Kubernetes/Certificates/CertificateSigningRequests.cs:66` (cadence), `:184-201` (boucle)
- **Gravité** : haute au-delà de quelques centaines de nœuds, négligeable en dessous     **Chemin** : tiède (démarrage, renouvellement)
- **Preuve** : mesuré (sonde, horloge virtuelle, signataire muet) : 1 `DELETE`, 1 `POST` et **183 `GET`** par tentative de 90 s, puis
  30 s de pause et on recommence
- **Coût actuel** : 2 `GET`/s par agent en attente, soit 1,5/s en moyenne si le signataire est absent. Chaque `GET` sans `resourceVersion`
  est une lecture linéarisable. Par calcul : 2 000 requêtes/s pour 1 000 agents en attente, 10 000/s pour 5 000. Le limiteur côté client n'y peut rien :
  c'est un seau par processus. Le cas survient au premier déploiement du DaemonSet, ou quand le signataire est en panne pendant une
  vague de renouvellements. Le débit du signataire (COO-2) fait durer la file.
- **Proposition** : garder les lectures à 50, 100 et 200 ms (elles couvrent le cas nominal), puis un seul watch :
  ```csharp
  await foreach (WatchEvent<V1CertificateSigningRequest> change in _api.WatchAsync<V1CertificateSigningRequest>(null,
      new WatchOptions { FieldSelector = "metadata.name=" + Options.Name, ResourceVersion = version }, bounded).ConfigureAwait(false))
  ```
  et, en secours, un `GET` toutes les 10 à 15 s avec gigue. 183 requêtes deviennent 3 + 1 watch.
  **Coût caché** : il faut le verbe `watch` dans `RbacRules.RequestsCertificates()` (`Manifests/Rbac.cs:174`, aujourd'hui `create`, `get`,
  `delete`). Sans toucher au RBAC, une cadence exponentielle plafonnée à 10 s avec gigue ramène déjà 183 `GET` à une quinzaine.

### COO-2 — `CertificateSigner` coûte cinq requêtes par certificat derrière le limiteur commun : environ 4 certificats par seconde
- **Où** : `src/Evariops.Kubernetes/Certificates/CertificateSigningRequests.cs:612` (`GET` par action), `:628` (`PUT approval`), `:635`
  (autorité relue), `:639` (`PUT status`) ; `:451` (client pris tel quel, avec sa limite)
- **Gravité** : moyenne     **Chemin** : tiède, par vagues
- **Preuve** : lecture (décompte des appels, débit calculé et non mesuré), limite par défaut `KubernetesApiOptions.cs:163` = 20 requêtes/s ; coûts CPU mesurés
- **Coût actuel** : une approbation (`GET` + `PUT`), puis une signature (`GET` + `GET` du Secret de l'autorité + `PUT`) : 5 requêtes, donc 4
  certificats/s au mieux si rien d'autre n'utilise le client. 1 000 agents attendent plus de 4 min alors que chacun abandonne à 90 s,
  supprime sa demande et la repose : le débit utile baisse encore. La CSR est décodée et sa signature vérifiée quatre fois par la décision
  (0,37 à 0,40 ms et 9 992 B chacune), une cinquième par `Sign`.
- **Proposition** : (a) donner au signataire une limite à lui, `api.WithRateLimit(...)`, documentée dans ses options ; (b) garder l'autorité
  entre deux signatures (COO-7) ; (c) mémoriser le verdict cryptographique par `(uid, octets de la requête)` : la seconde
  décision de `ActAsync` reste entière sur l'identité et les conditions, seule la vérification de signature d'octets identiques est
  réutilisée. On passe de 5 à 4 requêtes et de 5 à 1 vérification. Garantie à préserver : revérifier sur l'objet relu avant chaque écriture.

### COO-3 — Une admission mutante coûte 65 Ko pour un pod de 1,2 Ko

> **Corrigé depuis** : deux lectures de l'objet au lieu de trois, tampons loués, parseurs gardés par thread jusqu'à 3 Mio. Chiffres avec HOS-4.
- **Où** : `src/Evariops.Kubernetes/Admission/AdmissionHandler.cs:170-171` (deux désérialisations de plus), `:277` (trois
  `new SimdJsonParser()` par patch), `:246-251` (`ArrayBufferWriter` puis `ToArray`) ;
  `src/Evariops.Kubernetes.Client/Models/RawJson.cs` (`TryReadJson` : tampon qui double depuis 256 B, puis `ToArray`)
- **Gravité** : moyenne     **Chemin** : chaud (chaque requête d'admission)
- **Preuve** : mesuré, avant et après sur une copie modifiée du code

  | Pod de 1 220 B | Aujourd'hui | Corrigé |
  |---|--:|--:|
  | `ValidateAsync`, CREATE | 12 360 B | 7 608 B |
  | `ValidateAsync`, UPDATE | 22 456 B | 12 952 B |
  | `MutateAsync`, rien ne change | 30 872 B | 11 712 B |
  | `MutateAsync`, une étiquette | **65 808 B** | **12 480 B** |

- **Coût actuel** : l'objet est décodé quatre fois (enveloppe, contexte, `before`, `mutable`). `before` désérialise de nouveau les octets que
  `Read` vient de lire dans `context.Object`. Les trois parseurs neufs pèsent 34 160 B à eux seuls, contre 0 B réutilisés ; leur
  analyse passe de 13,1 à 5,3 µs.
- **Proposition** (compilée et mesurée) :
  ```csharp
  using var before = new PooledBufferWriter(1024);
  JsonCodec.Serialize(context.Object!, before);   // avant le mutateur, qui pourrait le modifier
  ...
  [ThreadStatic] private static SimdJsonParser[]? t_parsers;  // sortis de leur case pendant l'usage, rendus sous 3 Mio retenus
  ```
  et `using var buffer = new PooledBufferWriter(1024)` dans `RawJson.TryReadJson`. Le motif « deux parseurs par fil » existe déjà dans
  `MergePatch`. Étape suivante, d'API : une surcharge qui écrit la réponse dans un `IBufferWriter<byte>` (le `PipeWriter` de Kestrel)
  au lieu de rendre un `byte[]`.

### COO-4 — [BUG] Un certificat monté dont la validité commence quelques secondes plus tard est refusé pour toujours

> **Corrigé depuis** : un certificat, ou sa chaîne, qui n'est pas encore valide n'est plus refusé : il est relu à chaque sondage, dit une seule fois dans le journal, et pris dès qu'il est valide. Test : `A_certificate_not_valid_yet_is_taken_once_it_is`.
- **Où** : `src/Evariops.Kubernetes/Pods/MountedSecret.cs:286` et `:296` (version refusée mémorisée),
  `src/Evariops.Kubernetes/Certificates/MountedCertificate.cs:246` (`Trusts` juge à l'instant présent)
- **Gravité** : moyenne (rare, mais panne différée et muette)     **Chemin** : froid
- **Preuve** : reproduit. Volume avec `ca.crt`, certificat dont `NotBefore` = t0 + 30 s :
  ```
  t0       : Reload False, rotations 0
  t0 + 1 h : Reload False, rotations 0   (valide depuis t0 + 30 s)
  un processus démarré à t0 + 1 h le prend
  ```
- **Coût actuel** : le refus dépend de l'heure, mais il est mémorisé comme s'il dépendait du contenu. Une horloge de nœud en retard sur
  l'émetteur suffit : de plus de 5 min avec notre `CertificateAuthority`, qui antidate d'autant (`CertificateAuthority.cs:143`), de quelques
  secondes avec un émetteur qui n'antidate pas. L'ancien certificat reste servi jusqu'à son expiration, après un seul avertissement au
  journal. Seuls un nouveau contenu ou un redémarrage en sortent. Il faut un `ca.crt` monté : sans autorité, `Trusts` n'est pas appelé.
- **Proposition** : dans `MountedCertificate.Read`, lever une exception distincte pour « pas encore valide », que `Reload` traite comme
  l'échec du lecteur (`MountedSecret.cs:300`), donc relue à la scrutation suivante. À corriger avec COO-5, qui consulte aussi `_refused`.

### COO-5 — Chaque scrutation d'un volume monté relit tous ses fichiers avant de regarder si la version a changé

> **Corrigé depuis** : la version que nomme `..data` est regardée avant tout fichier. Par la même sonde, 3 fichiers inchangés : 4 360 → 440 B par scrutation, et la clé privée n'est plus recopiée. Un dossier simple, sans `..data`, se relit toujours. Test : `A_volume_that_did_not_change_is_not_read_again`.
- **Où** : `src/Evariops.Kubernetes/Pods/MountedSecret.cs:275` (tout est lu), `:282` (la version est comparée ensuite)
- **Gravité** : moyenne     **Chemin** : tiède (toutes les 10 s par volume, plus chaque événement du `FileSystemWatcher`)
- **Preuve** : mesuré, avant et après (3 fichiers, contenu inchangé, disposition du kubelet)
- **Coût actuel** : 27 à 39 µs et environ 4 300 B par scrutation. Un échange du kubelet déclenche 4 événements, donc 4 lectures
  complètes. La clé privée est recopiée sur le tas 8 640 fois par jour sans être effacée : c'est aussi un défaut d'hygiène.
- **Proposition** (compilée et mesurée : 1,5 à 2,7 µs, 432 B) :
  ```csharp
  // Le kubelet n'écrit jamais deux fois dans un dossier horodaté : même cible, même contenu.
  if (MountedSecret.TargetVersion(Directory) is { } target && (target == _version || target == _refused))
      return target == _version;
  ```
  La scrutation reste la garantie, le watcher le raccourci. Un dossier ordinaire (sans `..data`) garde sa lecture et son SHA-256.

### COO-6 — `ContainerLimits.Read` lève deux à trois exceptions par lecture dès qu'une limite manque, et alloue 40 Ko
- **Où** : `src/Evariops.Kubernetes/Pods/ContainerLimits.cs:61` et `:67-68` (repli v1 dès que v2 ne donne rien), `:228-238` (`ReadAllText`)
- **Gravité** : moyenne si l'application scrute sa mémoire, basse sinon (la bibliothèque ne l'appelle pas elle-même)     **Chemin** : tiède
- **Preuve** : mesuré
- **Coût actuel** : « illimité » (`max`) et « fichier absent » donnent tous deux `null`. Un conteneur v2 avec une limite de mémoire et sans
  limite de CPU, cas courant, va donc lire `cpu.cfs_quota_us` et `cpu.cfs_period_us` sous un dossier qui n'existe pas : 2 exceptions
  levées et rattrapées, 3 sans aucune limite. Une lecture coûte 119 µs et 41 704 B, contre 53 µs quand les deux limites existent ;
  37 360 B viennent de `File.ReadAllText`
  de quatre fichiers. La documentation dit « lisez-le quand il faut, rien n'est gardé », ce qui invite à l'appeler en boucle.
- **Proposition** : choisir la hiérarchie une fois (`File.Exists(root + "/cgroup.controllers")`, présent si et seulement si v2) et lire par
  `File.OpenHandle` + `RandomAccess.Read` dans un tampon de pile. Mesuré sur les quatre fichiers : 11 µs et 224 B contre 20 µs et
  37 360 B. Prévoir une boucle si `memory.stat` dépasse le tampon.

### COO-7 — L'autorité est relue, reparsée et revérifiée à chaque feuille et à chaque signature, et personne ne la libère après une signature
- **Où** : `src/Evariops.Kubernetes/Certificates/SecretBackedAuthority.cs:109` et `:112` (deux `GET` par `EnsureLeafAsync`),
  `src/Evariops.Kubernetes/Certificates/CertificateSigningRequests.cs:635` (autorité obtenue, jamais libérée), `:357` (propriété non dite)
- **Gravité** : moyenne     **Chemin** : tiède (par feuille et par passe ; par signature)
- **Preuve** : mesuré (coût d'`EnsureLeafAsync`) ; lecture (libération)
- **Coût actuel** : `EnsureLeafAsync` sur une feuille encore bonne coûte **2 `GET`, environ 2 ms et 19 480 B pour répondre « rien à faire »**.
  N feuilles font 2N `GET` par passe, dont N du même Secret, clé de l'autorité comprise. Côté signataire, la documentation de
  l'option renvoie à `EnsureAsync`, dont le contrat dit « the caller disposes it » ; `ActAsync` ne libère rien, donc chaque signature laisse un
  `X509Certificate2` et une clé native au finaliseur.
- **Proposition** : garder dans `SecretBackedAuthority` la dernière autorité avec son `resourceVersion`, et ajouter une surcharge
  d'`EnsureLeafAsync` qui prend le Secret de la feuille déjà en cache d'un informer. Ne **pas** ajouter un `using` dans `ActAsync` : les
  appelants qui rendent toujours la même instance (`Authority = _ => new(_authority)`, `ContractSuite.Operators.cs:473`) la verraient
  libérée sous eux. Écrire dans l'option que l'autorité appartient à qui la fournit. Risque : une autorité remplacée à la main doit être vue ;
  un `GET` conditionnel n'existant pas dans l'API, il faut un watch du Secret ou une durée de vie courte.

### COO-8 — Un renouvellement de bail paie deux délais emboîtés et reconstruit une URL qui ne change jamais
- **Où** : `src/Evariops.Kubernetes/Coordination/LeaseManager.cs:293`, `LeaseHeartbeat.cs:76`, `ExecutionEpoch.cs:316` et `:392` (`new Deadline`
  par appel, là où `LeaderElector.cs:79` réutilise un `CallDeadline`) ; `LeaderElector.cs:72`, `LeaseManager.cs:70`, `LeaseHeartbeat.cs:60`,
  `ExecutionEpoch.cs:108` (`Unthrottled()` garde le délai interne du client)
- **Gravité** : basse à l'unité, moyenne à des centaines de baux     **Chemin** : tiède
- **Preuve** : mesuré, avant et après sur une copie modifiée

  | Par battement | Aujourd'hui | Délai unique, réutilisé |
  |---|--:|--:|
  | `LeaderElector.RenewAsync` | 2 480 B | 2 288 B |
  | `ResourceLease.RenewAsync` | 2 816 B | 2 288 B |
  | `LeaseHeartbeat.BeatAsync` | 3 280 B | 2 944 B (délai interne seul ; −336 B de plus avec `CallDeadline`, estimé) |

- **Coût actuel** : chaque appel est déjà borné par `CallTimeout`, plus court que `RequestTimeout` par défaut (5 s ou moins contre 30 s) : le délai interne
  du client est redondant. En plus, `RequestUri.Of` (496 B) et l'analyse de l'URL par `HttpRequestMessage(string)` (304 B de plus qu'avec un
  `Uri` prêt) refont 800 B et environ 1 µs à chaque battement pour une adresse constante.
- **Proposition** : un client sans limiteur, dont le délai ne reste que s'il est le plus court, pour ces quatre types ; un `CallDeadline` par
  `ResourceLease` (ses écritures passent déjà une à une par `_writes`) ; puis un `Uri` gardé par bail :
  ```csharp
  internal KubernetesApi Bounded(TimeSpan callTimeout) => With(options => options with
  {
      RateLimit = null,
      RequestTimeout = options.RequestTimeout < callTimeout ? options.RequestTimeout : Timeout.InfiniteTimeSpan,
  });
  ```
  Avec l'`Uri`, l'électeur descendrait vers 1 490 B : **addition de mesures séparées, non vérifiée d'un bloc**.
- **À préserver, et vérifié à nos dépens** : le premier prototype retirait toujours le délai du client. Un client réglé plus court que `CallTimeout`
  le perdait : `CoordinationFaultTests.The_execution_epoch` passait de 1,9 à 31 s et dépassait une fois son plafond de 20 s. D'où la condition ci-dessus, avec
  laquelle la suite passe. Le budget du renouvellement est à revoir : il exige un écart d'au moins 0 avec `ReplaceAsync`, qui devient −192 B.
- **Aussi** : `LeaseHeartbeat.Renewal` (`LeaseHeartbeat.cs:151`) et `ExecutionEpoch.Renewal` (`ExecutionEpoch.cs:370`) réécrivent un patch dont seul l'horodatage change ;
  le préécrire et n'en remplacer que les octets de la date économiserait le tampon et sa copie (lecture).

### COO-9 — Un bail renouvelé par ressource : le coût est en écritures etcd, et rien n'est fourni pour les grouper
- **Où** : `src/Evariops.Kubernetes/Coordination/LeaseManager.cs:229-405` (`ResourceLease`, une boucle de renouvellement par appelant)
- **Gravité** : moyenne, si l'application tient des centaines de baux à la fois     **Chemin** : tiède
- **Preuve** : lecture et calcul
- **Coût actuel** : requêtes induites par composant, aux réglages par défaut :

  | Composant | Requêtes |
  |---|---|
  | `LeaderElector`, meneur / candidat | 0,5 `PUT`/s / 0,5 `GET`/s |
  | `ExecutionEpoch`, par processus | 0,2 `PATCH`/s + 0,2 `LIST`/s |
  | `LeaseHeartbeat` | 1 `PATCH` par battement, cadence de l'appelant |
  | `ResourceLease` × N | N `PUT` par période : 500 baux à 5 s = **100 écritures etcd/s** |
  | `LeaseManager.TryAcquireAsync`, bail pris | 2 (3 si `PodNamespace` est donné) |
  | `CertificateRequester`, en attente | 2 `GET`/s |
  | `CertificateSigner` | 5 par certificat |
  | `EnsureLeafAsync`, rien à faire | 2 `GET` |
  | `MountedSecret`, `ContainerLimits`, `DrainCoordinator`, `AdmissionHandler` | 0 |

- **Proposition** : pour les processus qui tiennent beaucoup de baux, un mode où le bail de ressource n'est pas renouvelé et vaut tant que
  l'**époque** de son détenteur vit : `ExecutionEpoch` fait déjà battre un seul bail par processus, `HasEnded` dit quand il s'est tu, et
  `TryAcquireAsync` sait déjà prendre par `otherHoldersEnded`. On passe de N écritures par période à 1. **Ce que cela retire** : un processus
  vivant dont une seule boucle est bloquée garde sa ressource. À offrir en option, pas à la place.

### COO-10 — Les `PATCH` demandés en `PartialObjectMetadata` reviennent en objets entiers, clé privée comprise pour un Secret

> **Corrigé depuis** : voir CLI-11.
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:438` (pas d'en-tête `Accept`, défaut dans le **lot 01**) ; subi par
  `LeaseHeartbeat.cs:82`, `ExecutionEpoch.cs:356`, `LeaderElector.cs:488` (le Pod entier), `SecretBackedAuthority.cs:130` (le Secret entier),
  `Operators/EventRecorder.cs:589`
- **Gravité** : moyenne     **Chemin** : tiède
- **Preuve** : mesuré, en-têtes envoyés :
  ```
  PATCH …/leases/node-1  Accept: application/json
  GET   …/leases/a       Accept: application/json;as=PartialObjectMetadata;g=meta.k8s.io;v=v1
  ```
- **Coût actuel** : l'appelant dit par le type qu'il ne veut que les métadonnées, et `GET`, `LIST` et `WATCH` le transmettent ; `PATCH` non. L'API
  server sérialise l'objet, le réseau le porte, le client l'analyse et le jette. Peu pour un bail, plusieurs Ko pour un Pod.
- **Proposition** : passer `accept: descriptor.IsMetadataOnly ? AcceptPartialObjectMetadata : null` à `SendAsync` dans `PatchCoreAsync`. À valider
  contre un vrai API server par la suite de contrat ; je ne l'ai pas fait.

### COO-11 — `MountedCertificate.ValidatePeer` construit une seconde chaîne X.509 à chaque connexion mTLS
- **Où** : `src/Evariops.Kubernetes/Certificates/MountedCertificate.cs:177-194` et `:76-96`
- **Gravité** : moyenne pour une application qui l'emploie (la bibliothèque ne le branche pas elle-même)     **Chemin** : chaud (par connexion)
- **Preuve** : mesuré sous verrou, vraies poignées de main `SslStream`, CPU du client et du serveur ensemble
- **Coût actuel** : 2 954 µs sans certificat client, 3 850 µs avec `ValidatePeer`, 3 562 µs avec `CertificateChainPolicy`. La plateforme construit sa
  chaîne, puis `ValidatePeer` en construit une autre. La vérification du client coûte 896 µs au lieu de 608, et 2 489 B de trop.
- **Proposition** : exposer une politique à donner à la plateforme, une par rotation :
  ```csharp
  var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
  policy.CustomTrustStore.AddRange(set.Authorities);   // SslServerAuthenticationOptions.CertificateChainPolicy
  ```
  Garantie vérifiée par sonde : mêmes verdicts sur six pairs (usage client, sans usage, usage serveur seul, autre autorité, expiré, sans
  certificat). Pour suivre les rotations, la politique doit être prise à chaque connexion (`TlsHandshakeCallbackOptions`), comme
  `ServerCertificateSelection` aujourd'hui. Côté **client**, la plateforme vérifierait aussi le nom, que `ValidatePeer` ignore : à réserver au serveur.

### COO-12 — Lire un certificat monté passe 20 ms dans un aller-retour PKCS#12 dont Linux n'a pas besoin
- **Où** : `src/Evariops.Kubernetes/Certificates/MountedCertificate.cs:231` ; même motif, `CertificateSigningRequests.cs:197`
- **Gravité** : basse     **Chemin** : froid (démarrage et rotation)
- **Preuve** : mesuré : `Export` + `LoadPkcs12` = 19 à 20 ms et 37 256 B, sur 23 à 38 ms pour tout `Read` ; `CreateFromPem` seul = 0,5 ms
- **Coût actuel** : sans effet en régime établi, mais ces 20 ms s'ajoutent au démarrage de tout processus qui sert un webhook, quand
  `docs/performance.md` compte 10 à 12 ms pour la première réponse de l'API server.
- **Proposition** : garder le certificat de `CreateFromPem` sous Linux (`OperatingSystem.IsLinux()`) et l'aller-retour ailleurs. Vérifié : une paire
  PEM sert une poignée de main sous Linux. Windows et macOS non essayés. Pour `:197`, le PKCS#12 sert aussi à garder la clé
  exportable : à revoir séparément.

### COO-13 — `TryAcquireAsync` commence par un `POST` voué à l'échec quand le bail est pris
- **Où** : `src/Evariops.Kubernetes/Coordination/LeaseManager.cs:119`
- **Gravité** : moyenne sous contention, nulle sinon     **Chemin** : tiède
- **Preuve** : mesuré : bail tenu par un autre = 2 requêtes, 25,0 µs, 6 848 B ; le seul `GET` = 6,0 µs, 2 496 B
- **Coût actuel** : le `POST` revient en 409, qui devient une exception levée puis rattrapée dans `CreateIfAbsentAsync`, puis vient le `GET`. Un
  appelant qui réessaie toutes les quelques secondes paie cela à chaque fois, et l'API server compte une écriture refusée.
- **Proposition** : quand `_silence` connaît déjà ce nom, c'est-à-dire que le bail a été vu tenu, commencer par le `GET` et ne faire le `POST`
  que sur un 404. Premier essai inchangé. Aucune garantie touchée : la prise reste un `PUT` sous `resourceVersion`.

### COO-14 — `ExecutionEpoch` relit toutes les époques toutes les 5 s, meneur ou non
- **Où** : `src/Evariops.Kubernetes/Coordination/ExecutionEpoch.cs:276` et `:390-426`
- **Gravité** : basse (2 ou 3 réplicas en pratique) ; quadratique si l'on donne une époque à chaque agent     **Chemin** : tiède
- **Preuve** : mesuré (une passe entière, temps indicatifs)

  | Époques listées | Réponse | Une passe | Dont `LIST` |
  |--:|--:|--:|--:|
  | 3 | 1,1 Ko | 17 à 22 µs, 10,5 Ko | 11 µs, 6,0 Ko |
  | 100 | 35 Ko | 0,19 à 0,24 ms, 160 Ko | 0,20 ms, 123 Ko |
  | 500 | 175 Ko | 1,2 à 1,3 ms, 767 Ko | 0,83 ms, 606 Ko |

- **Coût actuel** : N processus lisent N baux : à 500, 100 `LIST`/s et 17,5 Mo/s servis par l'API server (calcul). `PreviousLeadersEnded` reparcourt tout
  à chaque appel : 0,25 µs à 10, 32 µs à 500, sans allocation.
- **Proposition** : ne rien changer pour des réplicas, mais écrire dans la documentation du type que N se compte en réplicas. Si un usage plus
  large est voulu, un non-meneur peut lister moins souvent : le silence est compté depuis la première observation d'une version, donc
  l'observer plus tard ne peut que le **sous-estimer** (sûr), au prix d'une reprise retardée d'autant. Un watch n'aiderait pas : chaque bail
  change à chaque période.

### COO-15 — `DaemonSetRevisions` refait un `LIST` par pod tant que le contrôleur n'a pas observé la génération
- **Où** : `src/Evariops.Kubernetes/Pods/DaemonSets.cs:100` et `:111`
- **Gravité** : basse     **Chemin** : tiède, pendant un déploiement
- **Preuve** : lecture
- **Coût actuel** : la réponse n'est gardée qu'une fois `observedGeneration` rattrapé. Un appelant qui juge N pods dans cette fenêtre lance N
  `LIST` identiques de ControllerRevisions, chacune portant un modèle de pod complet dont seules les métadonnées et `revision` servent. `_latest`
  n'est jamais purgé (une entrée par DaemonSet supprimé : fuite minuscule).
- **Proposition** : partager l'appel en cours par `uid` (une `Task` gardée), et une surcharge qui juge un lot de pods. Ne pas garder la réponse
  avant l'observation : c'est ce qui rend le résultat juste.

### COO-16 — `CasRegister.ReplaceAsync` coûte deux fois son `PATCH`
- **Où** : `src/Evariops.Kubernetes/Coordination/CasRegister.cs:174-185`
- **Gravité** : basse     **Chemin** : froid à tiède
- **Preuve** : mesuré, valeur de 2 Ko : 13,6 µs et 14 048 B, contre 6,2 µs et 6 552 B pour le `PATCH` seul
- **Coût actuel** : l'objet en mémoire est sérialisé, relu pour en faire une copie, resérialisé, puis les deux textes sont comparés.
- **Proposition** : garder dans `Seen` les octets de `before`, calculés une fois par version. On économise une sérialisation ; la copie reste
  nécessaire, le codec modifiant l'objet. À faire seulement si un registre est écrit souvent.

### COO-17 — Petites allocations et réveils évitables
- **Où** et **coût** (**Gravité** : basse ; **Preuve** : mesuré, sauf mention) :
  - `LeaseSilence.cs:34` et `LeaseHeartbeat.cs:265` : `AddOrUpdate` recrée un nœud de 56 B même si la version n'a pas changé. Un `TryGetValue`
    d'abord suffit (145 à 168 ns et 56 B, contre 55 ns et 0 B pour la lecture seule).
  - `OperationLock.cs:84` : deux sous-chaînes par lecture d'un verrou tenu (96 B, 467 ns), 0 B quand il est libre. `IsActive` pourrait
    juger l'âge avant de les créer.
  - `ExecutionEpoch.cs:173` : `HasEnded` crée le nom du pod (32 B) avant de savoir s'il servira.
  - `LeaderGatedService.cs:148` : `Name` recalcule sa chaîne à chaque accès ; 168 B par sonde de vie, message compris.
  - `LeaderElector.cs:158` et `:511` : un réveil toutes les 500 ms pour vérifier l'échéance, plus un `Task.Delay` par période (environ 184 B de plus
    qu'un `PeriodicTimer`). Un minuteur unique réarmé à chaque renouvellement ferait mieux. Précaution : après une mise en veille de la
    machine, la vérification périodique rattrape vite, un minuteur long peut-être pas ; le tester avant de changer.
  - `MountedCertificate.cs:91` : `usages ?? []` crée une collection vide quand il n'y a pas d'usage (lecture).

## Challengé et conservé

- `LeadershipTerm`, `LeadershipTermGuard` : 10 ns, 0 B, sans verrou.
- `ILeadership.IsLeader` et `Term` : environ 49 ns dont 34 à 40 ns de lecture d'horloge. L'horloge est la garantie : on ne la met pas en cache.
- `CallDeadline` : réutilise son `CancellationTokenSource`, 0 B. C'est le modèle à étendre (COO-8).
- `DrainCoordinator` : 20 à 30 ns par requête à un fil, 141 ns à quatre fils qui ne font que cela. Des compteurs par cœur coûteraient plus en clarté
  qu'ils ne rendent, face à une requête HTTP ; l'ordre entre phase et compte est la garantie.
- `ServerCertificateSelection` : le contexte TLS est construit une fois par rotation et lu par connexion. Aucun fichier relu, aucune clé reparsée.
- Candidat qui interroge le bail toutes les 2 s : un watch recevrait autant d'événements, le bail changeant à cette cadence.
- `PUT` plutôt que `PATCH` pour l'électeur : la précondition `resourceVersion` porte sur tout l'objet.
- `FileSystemWatcher` par volume : j'attendais un fil par volume. Réfuté : 1 volume = +2 fils, 5 ou 20 volumes = +3.
- Scrutation à 10 s à côté du watcher : c'est elle la garantie (inotify manque sur certains systèmes de fichiers). Seul son coût change (COO-5).
- SHA-256 du contenu pour un dossier ordinaire : 32 µs toutes les 10 s, sans autre moyen sûr de voir un changement.
- `NextLeadership` à 100 ms : transitoire. `EpochCounter`, `CertificateAuthority`, `AskedNames`, `PodIdentity` : froids.
- `LeaderScope.Beat` 85 ns et `PodLifecycle.IsLeaving` 9 ns : 0 B.
- Deux `PUT` par demande de certificat (`approval`, puis `status`) : imposés par l'API.
- Journal interpolé : rien n'est formaté quand le niveau est coupé.
- `.csproj` et `PublicAPI` : cohérents, sans doublon ni entrée retirée.

## Hors lot

- **Lot 07** : `OperatorFaultTests.The_entity_runtime_from_the_finalizer_to_the_cleanup(fault: Timeout)` est instable sur machine chargée (3 échecs sur
  20 sur le code d'origine, 2 sur 20 sur ma copie, exécutions alternées) : « The answer began (201) and did not end in time. »
- **Lot 01** : COO-10 (`PatchCoreAsync`) et `RawJson.TryReadJson` (COO-3) se corrigent dans le client.
- **Lot 06** : `Webhooks.cs` recopie le corps de la requête (`ToArray`) avant `AdmissionHandler` ; ce coût s'ajoute à COO-3.

## Couverture

| Fichier | Lignes | Lu | Constats |
|---|--:|---|---|
| `Coordination/CasRegister.cs` | 190 | entier | COO-16 |
| `Coordination/EpochCounter.cs` | 108 | entier | aucun |
| `Coordination/ExecutionEpoch.cs` | 502 | entier | COO-8, COO-10, COO-14, COO-17 |
| `Coordination/ILeadership.cs` | 34 | entier | aucun |
| `Coordination/LeaderElector.cs` | 534 | entier | COO-8, COO-10, COO-17 |
| `Coordination/LeaderElectorOptions.cs` | 129 | entier | aucun |
| `Coordination/LeaderGatedService.cs` | 162 | entier | COO-17 |
| `Coordination/LeadershipTerm.cs` | 193 | entier | aucun |
| `Coordination/LeaseHeartbeat.cs` | 270 | entier | COO-8, COO-10, COO-17 |
| `Coordination/LeaseManager.cs` | 405 | entier | COO-8, COO-9, COO-13 |
| `Coordination/LeaseSilence.cs` | 62 | entier | COO-17 |
| `Coordination/NextLeadership.cs` | 30 | entier | aucun |
| `Coordination/OperationLock.cs` | 201 | entier | COO-17 |
| `Certificates/AskedNames.cs` | 74 | entier | aucun |
| `Certificates/CertificateAuthority.cs` | 240 | entier | aucun |
| `Certificates/CertificateSigningRequests.cs` | 685 | entier | COO-1, COO-2, COO-7, COO-12 |
| `Certificates/MountedCertificate.cs` | 260 | entier | COO-4, COO-11, COO-12, COO-17 |
| `Certificates/SecretBackedAuthority.cs` | 207 | entier | COO-7, COO-10 |
| `Pods/ContainerLimits.cs` | 239 | entier | COO-6 |
| `Pods/DaemonSets.cs` | 145 | entier | COO-15 |
| `Pods/DrainCoordinator.cs` | 230 | entier | aucun |
| `Pods/MountedSecret.cs` | 342 | entier | COO-4, COO-5 |
| `Pods/PodIdentity.cs` | 136 | entier | aucun |
| `Admission/AdmissionHandler.cs` | 336 | entier | COO-3 |
| `Admission/AdmissionReview.cs` | 155 | entier | aucun |
| `Evariops.Kubernetes.csproj` | 56 | entier | aucun |
| `PublicAPI.Shipped.txt` | 1 | entier | aucun |
| `PublicAPI.Unshipped.txt` | 1 664 | cohérence seulement (doublons, retraits) | aucun |

Il n'y a aucun fichier `.cs` à la racine du projet.
