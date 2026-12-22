# Lot 1 — Client : transport et informers

> Le chemin de lecture d'un événement est bien tenu : ni boxing, ni DOM, un parseur chaud, une distribution à 0 octet. Le coût restant
> est ailleurs : dans ce qui est décodé puis jeté (`managedFields`), dans ce qui entoure chaque requête (URL, `Uri`, machines à états
> async) et dans ce que chaque watch garde en mémoire. Deux points sont invisibles des budgets actuels, parce que ceux-ci mesurent un
> gestionnaire synchrone et un pod sans `managedFields`.

Sonde : pod réaliste de 1 409 octets en événement, 2 518 avec ses `managedFields` (deux gestionnaires : contrôleur et kubelet).
.NET 11, JIT, compilation par paliers désactivée.

## Constats

### CLI-1 — `managedFields` est décodé à chaque événement, puis jeté
- **Où** : `src/Evariops.Kubernetes.Client/Informers/InformerCore.cs:591`
- **Gravité** : haute     **Chemin** : chaud (par événement de watch et par objet listé)
- **Preuve** : mesuré
- **Coût actuel** : `KeepManagedFields` vaut `false` par défaut, mais l'objet est d'abord entièrement matérialisé, puis
  `metadata.ManagedFields = null`. Le même événement passe de 4 480 à **8 208 octets (+83 %)** et de 8,6 à 12,7 µs (+48 %).
  L'API server renvoie toujours ce champ : c'est le cas normal, pas un cas limite.
- **Proposition** : en cours de prototypage, voir plus bas.

### CLI-2 — [BUG] Un appelant annulé dans le limiteur de débit garde son jeton
- **Où** : `src/Evariops.Kubernetes.Client/Internal/TokenBucket.cs:36`, `src/Evariops.Kubernetes.Client/KubernetesApi.cs:308`
- **Gravité** : moyenne     **Chemin** : tiède (dès que le limiteur retient)
- **Preuve** : mesuré, à l'horloge manuelle. 100 attentes annulées, puis un nouvel appelant : il attend **5 050 ms** au lieu de 50.
- **Coût actuel** : `Reserve()` débite avant l'attente ; `Task.Delay` annulé ne rend rien. Une vague d'annulations (délai de passe
  dépassé, arrêt d'un contrôleur) gèle les suivants pour des requêtes jamais parties. `rate.Limiter.Wait` de Go rend la réservation.
- **Proposition** : une méthode `Refund()` sous le même verrou (`_tokens = Math.Min(_burst, _tokens + 1)`), appelée dans un `catch`
  de `OperationCanceledException` autour du `Task.Delay` de `SendCoreAsync`, et dans `WaitAsync`.

### CLI-3 — Les budgets par requête ne voient pas les machines à états async
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs`, `src/Evariops.Kubernetes.Client/KubernetesApi.cs:246`
- **Gravité** : moyenne     **Chemin** : chaud (par requête)
- **Preuve** : mesuré, tous threads confondus, avec un gestionnaire qui rend la main avant sa réponse et avant son corps
- **Coût actuel** : le gestionnaire de test répond de façon synchrone, donc aucune machine à états n'est mise sur le tas. Un réseau
  réel suspend toujours. Hors objet et hors plancher du gestionnaire :

  | | synchrone (ce que mesurent les budgets) | asynchrone (la production) |
  |---|--:|--:|
  | `GET V1Pod` | ~1 020 B | ~2 180 B |
  | `PATCH V1Pod` | ~1 580 B | ~2 700 B |

  Cinq méthodes s'emboîtent : `GetAsync` → `FetchAsync` → `SendAsync` → `SendCoreAsync` → `ReadBodyAsync`.
- **Proposition** : ajouter un budget asynchrone (`GC.GetTotalAllocatedBytes(true)`), puis réduire l'emboîtement : voir CLI-4.

### CLI-5 — Construire l'URL coûte plus que la requête elle-même
- **Où** : `src/Evariops.Kubernetes.Client/Internal/RequestUri.cs:38`, `:96`
- **Gravité** : moyenne     **Chemin** : chaud (par requête)
- **Preuve** : mesuré
- **Coût actuel** : 472 B et 205 ns pour un GET, 808 B et 278 ns pour un PATCH avec `fieldManager`, alors que la chaîne finale en
  demande 160 et 52 ns. S'y ajoute `new Uri` : 304 B et 598 ns, dont 206 ns de canonicalisation inutile, puisque le chemin est déjà
  échappé. `StringBuilder` + `char[]`, ajout caractère par caractère, `StringBuilder` séparé pour la requête.
- **Proposition** : voir plus bas, prototype en cours.

### CLI-6 — Chaque watch garde cinq fois son plus gros événement
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs` (`new SimdJsonParser()`, `KeptWatchParserBytes`)
- **Gravité** : moyenne     **Chemin** : mémoire résidente
- **Preuve** : mesuré : 22 Ko après de petits événements, 0,5 Mo après un événement de 100 Ko, 2,5 Mo après 500 Ko, 7,5 Mo après 1,5 Mo.
- **Coût actuel** : le parseur n'est lâché qu'au-delà de 16 Mio. Un opérateur qui observe 10 types, dont des ConfigMap ou des Secret
  Helm volumineux, peut garder des dizaines de Mo pour des événements passés.
- **Proposition** : le parseur ne sert jamais à travers un `await`. Prendre celui du thread pour un petit événement et
  `LargeParsers` au-delà de `JsonCodec.SmallDocument`, comme le font déjà les réponses.
