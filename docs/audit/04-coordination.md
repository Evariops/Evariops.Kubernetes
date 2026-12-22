# Lot 04 — Coordination et périphérie

> En cours : sources lues en entier ; rédaction des constats.

## Constats

### COO-1 — `CertificateRequester` interroge l'API deux fois par seconde pendant 90 s : à l'échelle d'un DaemonSet, c'est un DDoS du plan de contrôle
- **Où** : `src/Evariops.Kubernetes/Certificates/CertificateSigningRequests.cs:66` (cadence), `:184-201` (boucle)
- **Gravité** : haute au-delà de quelques centaines de nœuds, négligeable en dessous     **Chemin** : tiède (démarrage, renouvellement)
- **Preuve** : mesuré (sonde, horloge virtuelle, signataire muet) : 1 `DELETE`, 1 `POST` et **183 `GET`** par tentative de 90 s, puis
  30 s de pause et on recommence
- **Coût actuel** : 2 `GET`/s par agent en attente, soit 1,5/s en moyenne si le signataire est absent. Chaque `GET` sans `resourceVersion`
  est une lecture linéarisable. Pour 1 000 agents : 2 000 requêtes/s ; pour 5 000 : 10 000/s. Le limiteur côté client n'y peut rien :
  c'est un seau par processus. Le cas survient au premier déploiement du DaemonSet, ou quand le signataire est en panne pendant une
  vague de renouvellements. COO-2 garantit en plus que la file dure.
- **Proposition** : garder les lectures à 50, 100 et 200 ms (elles couvrent le cas nominal), puis un seul watch :
  ```csharp
  await foreach (WatchEvent<V1CertificateSigningRequest> change in _api.WatchAsync<V1CertificateSigningRequest>(null,
      new WatchOptions { FieldSelector = "metadata.name=" + Options.Name, ResourceVersion = version }, bounded).ConfigureAwait(false))
  ```
  (noms des options à ajuster) et, en secours, un `GET` toutes les 10 à 15 s avec gigue. 183 requêtes deviennent 3 + 1 watch.
  **Coût caché** : il faut le verbe `watch` dans `RbacRules.RequestsCertificates()` (`Manifests/Rbac.cs:174`, aujourd'hui `create`, `get`,
  `delete`). Sans toucher au RBAC, une cadence exponentielle plafonnée à 10 s avec gigue ramène déjà 183 `GET` à une quinzaine.

### COO-2 — `CertificateSigner` coûte cinq requêtes par certificat derrière le limiteur commun : environ 4 certificats par seconde
- **Où** : `src/Evariops.Kubernetes/Certificates/CertificateSigningRequests.cs:612` (`GET` par action), `:628` (`PUT approval`), `:635`
  (autorité relue), `:639` (`PUT status`) ; `:451` (client pris tel quel, avec sa limite)
- **Gravité** : moyenne     **Chemin** : tiède, par vagues
- **Preuve** : lecture (décompte des appels), limite par défaut `KubernetesApiOptions.cs:163` = 20 requêtes/s ; coûts CPU mesurés
- **Coût actuel** : une approbation (`GET` + `PUT`), puis une signature (`GET` + `GET` du Secret de l'autorité + `PUT`) : 5 requêtes, donc 4
  certificats/s au mieux si rien d'autre n'utilise le client. 1 000 agents attendent plus de 4 min alors que chacun abandonne à 90 s,
  supprime sa demande et la repose : le débit utile baisse encore. La CSR est décodée et sa signature vérifiée quatre fois par la décision
  (0,37 à 0,40 ms et 9 992 B chacune), une cinquième par `Sign`.
- **Proposition** : (a) donner au signataire une limite à lui, `api.WithRateLimit(...)`, documentée dans ses options ; (b) garder l'autorité
  entre deux signatures (COO-7) ; (c) mémoriser le verdict cryptographique par `(uid, octets de la requête)` : la seconde
  décision de `ActAsync` reste entière sur l'identité et les conditions, seule la vérification de signature d'octets identiques est
  réutilisée. On passe de 5 à 4 requêtes et de 5 à 1 vérification. Garantie à préserver : revérifier sur l'objet relu avant chaque écriture.

### COO-3 — Une admission mutante coûte 65 Ko pour un pod de 1,2 Ko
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
  l'émetteur suffit. L'ancien certificat reste servi jusqu'à son expiration, après un seul avertissement au journal.
- **Proposition** : dans `MountedCertificate.Read`, lever une exception distincte pour « pas encore valide », que `Reload` traite comme
  l'échec du lecteur (`:300`), donc relue à la scrutation suivante. À corriger avec COO-5, qui consulte aussi `_refused`.

### COO-5 — Chaque scrutation d'un volume monté relit tous ses fichiers avant de regarder si la version a changé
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

### COO-6 — `ContainerLimits.Read` lève deux à trois exceptions par lecture dans la configuration la plus courante, et alloue 40 Ko
- **Où** : `src/Evariops.Kubernetes/Pods/ContainerLimits.cs:61` et `:67-68` (repli v1 dès que v2 ne donne rien), `:228-238` (`ReadAllText`)
- **Gravité** : moyenne si l'application scrute sa mémoire, basse sinon (la bibliothèque ne l'appelle pas elle-même)     **Chemin** : tiède
- **Preuve** : mesuré
- **Coût actuel** : « illimité » (`max`) et « fichier absent » donnent tous deux `null`. Un conteneur v2 avec une limite de mémoire et sans
  limite de CPU, cas courant, va donc lire `cpu.cfs_quota_us` et `cpu.cfs_period_us` sous un dossier qui n'existe pas : 2 exceptions
  levées et rattrapées, 3 sans aucune limite. Une lecture coûte 65 à 222 µs et 41 704 B, dont 37 360 B pour `File.ReadAllText`
  de quatre fichiers. La documentation dit « lisez-le quand il faut, rien n'est gardé », ce qui invite à l'appeler en boucle.
- **Proposition** : choisir la hiérarchie une fois (`File.Exists(root + "/cgroup.controllers")`, présent si et seulement si v2) et lire par
  `File.OpenHandle` + `RandomAccess.Read` dans un tampon de pile. Mesuré sur les quatre fichiers : 11 µs et 224 B contre 20 µs et
  37 360 B. Prévoir une boucle si `memory.stat` dépasse le tampon.

