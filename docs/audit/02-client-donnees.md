# Lot 02 — Client : données

> Le code écrit à la main est propre : pas de LINQ, pas de réflexion, collections lues à la taille exacte. Ce qui coûte vient d'ailleurs.
> **Le codec généré ne sait rien de Kubernetes** : il lit `managedFields` pour le jeter, réalloue des chaînes déjà tenues, et n'offre pas de copie. DAT-1, DAT-2 et DAT-9 en portent l'essentiel : un événement de pod passe de 21,2 à 8,0 Ko, une `DeepCopy` de 26 à 3 µs (prototypes mesurés).
> **Trois algorithmes sont quadratiques** : `MergePatch.Diff` sur une grande table (DAT-8, 230 ms à 4 000 clés), `StoredList` (DAT-12), `YamlReader` en flux (DAT-19).
> Un vrai bug, sur des valeurs absurdes : `ResourceQuantity` lit ce qu'il ne sait pas écrire (DAT-5).
> Les temps viennent d'une machine partagée : lire les rapports, pas les absolus.

## Constats

### DAT-1 — `managedFields` est matérialisé à chaque événement et à chaque élément de liste, puis jeté
- **Où** : `src/Evariops.Kubernetes.Client/Models/Generated/V1ObjectMeta.g.cs:86` (membre `ManagedFields`), `src/Evariops.Kubernetes.Client/Models/RawJson.cs:55-58` ; jeté dans `src/Evariops.Kubernetes.Client/Informers/InformerCore.cs:593`
- **Gravité** : haute     **Chemin** : chaud (par événement de watch et par élément de LIST d'un informer)
- **Preuve** : mesuré, .NET 11. 10 000 pods distincts en rotation, 7 018 o de JSON chacun dont 2 741 o de `managedFields` en 2 entrées. L'« après » est un prototype complet : copie du client, codec de `V1ObjectMeta` où le membre est sauté par `reader.Skip()`

| Lecture d'un `V1Pod` par `JsonCodec.Deserialize` | Octets alloués | Temps (ratio) |
|---|--:|--:|
| aujourd'hui | 21 219 | 1 |
| `managedFields` sauté dans le codec | 12 179 | 0,76 |
| sauté, et chaînes prises dans un pool (DAT-2) | 8 002 | 0,61 |

- **Coût actuel** : 9 040 o par événement (43 %) pour un arbre que `Upsert` annule aussitôt, `KeepManagedFields` étant faux par défaut. 3 176 o sont l'arbre lui-même, 5 864 o les `ArrayBufferWriter` de `RawJson` (DAT-3). Le budget « événement MODIFIED : 0 o hors objet » ne le voit pas : son pod n'a pas de `managedFields`, et l'arbre jeté y compterait comme « l'objet ».
- **Proposition** : écrire à la main le codec de `V1ObjectMeta` (15 membres ; le générateur de SimdJson appelle alors `TryReadJson` par contrainte, comme pour `KubeTime`), ou le faire émettre par `tools/ModelGenerator`, avec un saut demandé par l'appelant :

```csharp
// V1ObjectMeta, membre "managedFields"
if (ReadScope.SkipManagedFields) { reader.Skip(); continue; }   // Skip est O(1) : le ruban connaît la fin du tableau

// l'informer, autour du décodage synchrone d'une ligne ou d'une page
[ThreadStatic] internal static bool SkipManagedFields;          // posé et remis dans un try/finally
```
  Gain : −9 040 o et −24 % de temps par événement sur ce pod, davantage avec plus de gestionnaires. Risque : le drapeau doit rester faux pour `GetAsync`, `ListAsync` et les écritures (un `ReplaceAsync` de l'objet lu renverrait un `managedFields` vide), et ne pas franchir un `await`. À garder par un budget d'allocation dont le pod porte des `managedFields`.

### DAT-2 — Chaque événement alloue à nouveau des chaînes que le processus tient déjà
- **Où** : tous les codecs de `src/Evariops.Kubernetes.Client/Models/Generated/` (756 `TryGetString` et 32 `GetString` dans le code produit)
- **Gravité** : haute     **Chemin** : chaud (par événement), et mémoire retenue par les caches
- **Preuve** : mesuré, même banc que DAT-1. Un pod porte 97 chaînes (4 952 o) dont 68 distinctes ; seules celles qui lui sont propres (nom, uid, version, IP, volume du jeton, identifiant de conteneur, environ 730 o) ne se partagent pas

| 10 000 pods | Sans pool | Avec pool |
|---|--:|--:|
| Octets par lecture, `managedFields` sautés | 12 179 | 8 002 |
| Temps par lecture (ratio) | 1 | 0,81 |
| Tas retenu par le cache | 121,4 Mo | 79,5 Mo |

- **Coût actuel** : environ 4 200 o par événement et 4,2 Ko par pod tenu en cache, plus le travail du GC, puisque les objets remplacés meurent vieux.
- **Proposition** : `docs/performance.md` attend FR-3 de SimdJson. **Ce n'est pas nécessaire** : l'accès public `reader.GetUtf8String()` suffit, si `tools/ModelGenerator` écrit les codecs lui-même (le prototype reprend le code de SimdJson en y remplaçant les 788 appels). Le pool du prototype, sans collision à gérer (une case perdue coûte une allocation, jamais une erreur) :

```csharp
if (utf8.Length is 0 or > 80) { /* "" ou chaîne neuve */ }
ulong h = (first8 ^ BitOperations.RotateLeft(last8, 29) ^ (ulong)utf8.Length) * 0x9E3779B97F4A7C15UL;
ref string? slot = ref slots[(int)(h >> 52)];                      // 4 096 cases, 32 Ko
if (slot is { } known && known.Length == utf8.Length && Ascii.Equals(utf8, known)) return known;
return slot = Encoding.UTF8.GetString(utf8);
```
  Le pool appartient à l'informer (un seul lecteur par watch), pas au thread : la boucle de watch change de thread. Ne pas y mettre les objets lus par `GetAsync`, dont la vie est courte, ni les Secrets (des valeurs resteraient en mémoire après leur objet). Étape intermédiaire sans toucher au générateur : le codec manuel de `V1ObjectMeta` et `V1OwnerReference` de DAT-1 peut déjà prendre ses clés, valeurs de labels, `namespace`, `kind` et `apiVersion` dans le pool.

### DAT-3 — `RawJson` se lit par un `ArrayBufferWriter` neuf, qui double, puis se recopie

> **Corrigé depuis** : en partie : la valeur est lue dans un tampon loué et copiée une fois, à sa taille. Les copies de `managedFields` elles-mêmes restent (DAT-1, CLI-1). Liste de 500 pods avec leurs `managedFields` : 4,63 → 1,29 B par octet lu.
- **Où** : `src/Evariops.Kubernetes.Client/Models/RawJson.cs:55-58`
- **Gravité** : moyenne     **Chemin** : chaud pour un webhook d'admission (`object` et `oldObject` de chaque revue) ; tiède ailleurs (`managedFields` d'un GET, schéma d'une CRD)
- **Preuve** : mesuré. Un objet de 7 007 o coûte 23 360 o alloués, une valeur de 8 o (`"string"`, une entrée d'`enum`) 368 o ; la valeur gardée en demande 7 056 et 56
- **Coût actuel** : 3,3 fois la taille utile, 6,5 fois pour une petite valeur : 256, 512, 1 024… jusqu'à 8 192 o, puis `ToArray()`
- **Proposition** : écrire dans un tampon du thread et ne copier qu'une fois, à la taille exacte :

```csharp
[ThreadStatic] private static PooledBufferWriter? t_scratch;
...
PooledBufferWriter scratch = t_scratch ?? new PooledBufferWriter(1024);
t_scratch = null;                                    // une lecture imbriquée prend le sien
scratch.Clear();
reader.GetElement().WriteTo(scratch);
value = new RawJson(scratch.WrittenSpan.ToArray());
if (scratch.WrittenCount <= 128 * 1024) { t_scratch = scratch; } else { scratch.Dispose(); }
```
  Gain : −16,3 Ko par objet de 7 Ko, le double pour une revue d'`UPDATE`. Aucune garantie touchée. À demander en plus à SimdJson : la tranche d'entrée d'un élément (`GetRawUtf8()`), qui remplacerait la réécriture par une copie.

### DAT-4 — `ResourceQuantity` cherche son suffixe par divisions décimales répétées
- **Où** : `src/Evariops.Kubernetes.Client/Models/ResourceQuantity.cs:255-273` (13 tours, chacun `Pow10` en boucle et un reste décimal), `:226-238`, `:119`, `:137`, `:324-332`
- **Gravité** : moyenne     **Chemin** : chaud en écriture (chaque `DeepCopy`, `Diff`, hachage de statut d'un objet à `resources`), chaud en lecture
- **Preuve** : mesuré, contre un prototype : écrire `100m` 983 ns contre 15 (×65), `2` 844 contre 9 (×91), `512Mi` 183 contre 11 (×16) ; lire `100m` 174 ns contre 21 (×8), `512Mi` 88 contre 12 (×7). Le pod type porte 8 quantités : leur écriture prend 3,9 µs, 15 % de sa `DeepCopy`
- **Coût actuel** : 0 o alloué, mais dix à treize tours de boucle, chacun avec une puissance de dix recalculée, une division pour `1m / Pow10(n)` et un reste décimal
- **Proposition** : un chemin rapide sur 64 bits, le code actuel gardé pour le reste (plus de 18 chiffres, plus de 9 décimales, `DecimalExponent`). À l'écriture :

```csharp
Span<int> bits = stackalloc int[4];
decimal.GetBits(value, bits);
int scale = (bits[3] >> 16) & 0xFF;
ulong m = (uint)bits[0] | (ulong)(uint)bits[1] << 32;            // bits[2] != 0 : code général
while (scale > 0 && m % 10 == 0) { m /= 10; scale--; }
if (format == QuantityFormat.BinarySI && scale == 0)
{
    int power = Math.Min(BitOperations.TrailingZeroCount(m) / 10, 6);   // Ki, Mi... : un décalage
    m >>= 10 * power;
}
else { /* ramener scale à un multiple de 3 (m *= 10), puis diviser par 1000 tant que m % 1000 == 0 */ }
```
  À la lecture : une mantisse `ulong`, une échelle, puis `new decimal(lo, mid, hi, negative, scale)` ou un décalage pour `Ki`...`Ei`. Équivalence vérifiée sur 2 000 000 de quantités tirées au hasard : 89 % des lectures et 61 % des écritures passent par le chemin rapide, 0 écart de valeur, de format ou de texte.

### DAT-5 — [BUG] `ResourceQuantity` lit des valeurs qu'il ne sait pas écrire : `OverflowException`

> **Corrigé depuis** : une valeur trop grande pour compter ses nano-unités est arrondie, vers le haut, à la plus fine unité qu'un `decimal` sait compter. Le test aléatoire a montré un second défaut : l'écriture produisait des nombres de 29 chiffres que la lecture refusait ; elle les accepte quand ils tiennent dans un `decimal`. Tests : `Whatever_quantity_reads_also_writes_and_reads_back_the_same` (100 000 tirages), `Quantities_at_the_edges_of_a_decimal_read_and_write`.
- **Où** : `src/Evariops.Kubernetes.Client/Models/ResourceQuantity.cs:262` (`value / unit`), par `WriteJson:358` et `ToString:399`
- **Gravité** : basse     **Chemin** : froid (valeur absurde), mais posée par un tiers
- **Preuve** : mesuré, 21 916 cas sur 2 000 000 de quantités tirées au hasard, bornées à 10^18 en mantisse. Reproduction : `ResourceQuantity.Parse("104911551000.1110Pi").ToString()` lève `System.OverflowException`
- **Coût actuel** : au-delà de `RoundedBelow` (10^19), une valeur non entière se divise par 0,001, 10^-6 ou 10^-9 et sort de `decimal`. Un champ `x-kubernetes-int-or-string` d'une ressource personnalisée garde le texte tel quel : tout `DeepCopy`, `Diff` ou hachage de statut de cet objet lève alors, à chaque passe
- **Proposition** : au-delà de `RoundedBelow`, arrondir à l'entier supérieur (`decimal.Ceiling` ou `Floor` selon le signe) avant la boucle ; l'API server ne garde pas de fraction à cette échelle. Test : aller-retour de valeurs tirées au hasard, `TryParse` puis `TryFormat` sans exception.

### DAT-6 — Une date occupe 24 octets par champ, un entier de 8 suffit
- **Où** : `src/Evariops.Kubernetes.Client/Models/KubeTime.cs:12`, `MicroTime.cs:12` (`private readonly DateTimeOffset _value`)
- **Gravité** : basse     **Chemin** : tiède (mémoire retenue par le cache, 36 champs dans les modèles)
- **Preuve** : mesuré : `KubeTime` 16 o, `KubeTime?` 24 o ; `V1ObjectMeta` 184 o, `V1PodCondition` 112 o, `V1LeaseSpec` 104 o. Les deux constructeurs forcent l'UTC : le décalage gardé vaut toujours 0
- **Coût actuel** : 8 o morts par date nullable, présente ou non : 16 o par `V1ObjectMeta`, `V1PodCondition` ou `V1LeaseSpec`, soit une centaine d'octets par pod (lecture : 2 dates dans les métadonnées, 2 par condition, 1 à 2 par état de conteneur)
- **Proposition** : `private readonly long _utcTicks;` et `public DateTimeOffset Value => new(_utcTicks, TimeSpan.Zero);`. L'API publique, l'égalité et l'ordre ne changent pas ; `default(KubeTime)` reste l'an 1. Seul risque : un `MemoryMarshal` sur la structure, que rien ne fait dans `src/`.

### DAT-7 — Les gros modèles paient leurs champs rares dans chaque instance
- **Où** : `tools/ModelGenerator/Program.cs` (une propriété automatique par membre de l'API) ; `Models/Generated/V1Volume.g.cs`, `V1PodSpec.g.cs`, `V1Container.g.cs`, `V1PodStatus.g.cs`, `V1JSONSchemaProps.g.cs`
- **Gravité** : moyenne     **Chemin** : chaud (alloué à chaque événement, retenu par le cache)
- **Preuve** : mesuré par parcours du graphe d'un pod réaliste : 49 objets, 4 352 o, dont 1 544 o de références nulles et 444 o de valeurs nulles. Un `V1Volume` pèse 264 o pour 2 champs posés sur 31, un `V1PodSpec` 336 o pour 44 champs, un `V1JSONSchemaProps` 408 o
- **Coût actuel** : 2,0 Ko de vide par pod, 16 % du graphe sans `managedFields`, et 25 % une fois DAT-1 et DAT-2 faits. Environ 20 Mo pour 10 000 pods en cache
- **Proposition** : le générateur range les membres rares (liste tenue dans l'outil : sources de volume dépréciées, `ephemeralContainers`, `overhead`, `resourceClaims`...) dans un objet auxiliaire, alloué à la première écriture. L'API publique ne change pas :

```csharp
private Rare? _rare;
public V1CephFSVolumeSource? Cephfs
{
    get => _rare?.Cephfs;
    set { if (value is not null || _rare is not null) { (_rare ??= new Rare()).Cephfs = value; } }
}
private sealed class Rare { public V1CephFSVolumeSource? Cephfs; /* ... */ }
```
  `V1Volume` passerait de 264 o à environ 72 (nom, configMap, secret, emptyDir, projected, hostPath, `_rare`). Gain estimé, non prototypé : 1,2 Ko par pod. Risque : une indirection de plus sur un membre rare ; vérifier que le générateur SimdJson accepte des propriétés non automatiques (il les lit et les écrit par leurs accesseurs, lecture).

### DAT-8 — `MergePatch.Diff` est quadratique en nombre de clés : 230 ms pour un ConfigMap de 100 Ko

> **Corrigé depuis** : les deux objets sont parcourus de front ; quand l'ordre diffère, un index prend le relais. 4 000 clés : 173 → 0,98 ms dans le même ordre, 163 → 2,7 ms dans un autre. Prix : 10 clés dans un autre ordre passent de 3,2 à 3,6 µs, et l'index alloue (13,7 Ko à 100 clés). 60 000 paires tirées au hasard donnent le même patch que l'ancien code.
- **Où** : `src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:211`, `:223`, `:290`, `:305` (`TryGetProperty`, balayage linéaire, une fois par clé et par passe)
- **Gravité** : haute     **Chemin** : tiède pour un petit objet, bloquant pour une grande table (`UpdateAsync` optimiste, `CasRegister`, `StatusWriter` d'un statut à dictionnaire)
- **Preuve** : mesuré, une seule valeur changée, la dernière : 10 clés 7 µs ; 100 clés 174 µs ; 1 000 clés 16 ms ; 4 000 clés (103 Ko de JSON) 230 ms. Dix fois plus de clés coûte cent fois plus
- **Coût actuel** : jusqu'à quatre recherches linéaires par clé (deux dans `EquivalentObject`, deux dans `WriteObjectDiff`). Un ConfigMap peut faire 1 Mio ; le calcul est synchrone et tient un thread du pool
- **Proposition** : les deux côtés sortent du même codec, donc dans le même ordre. Parcourir les deux énumérateurs de front, et ne chercher que là où les noms divergent :

```csharp
// null : l'ordre des membres diffère, le chemin général répond.
private static bool? SameWalk(SimdJsonElement a, SimdJsonElement b, Level level, MergeScope scope)
{
    SimdJsonObjectEnumerator x = a.EnumerateObject(), y = b.EnumerateObject();
    while (true)
    {
        bool more = x.MoveNext();
        if (more != y.MoveNext()) { return null; }
        if (!more) { return true; }
        ReadOnlySpan<byte> name = x.Current.Utf8Name;
        if (!y.Current.NameEquals(name)) { return null; }
        if (Skip(level, scope, name)) { continue; }
        SimdJsonElement u = x.Current.Value, v = y.Current.Value;
        if (IsAbsent(u) != IsAbsent(v)) { return false; }
        if (!IsAbsent(u) && !EquivalentValue(u, v, Child(level, name), scope)) { return false; }
    }
}
```
  Dans le chemin général, un curseur par côté essaie d'abord le membre suivant, puis `TryGetProperty`. Prototype mesuré : 100 clés ×8,5, 1 000 clés ×80, 4 000 clés ×327 (0,5 ms) ; le pod dont seule la phase change passe de 39,5 à 23,5 µs, un seul parcours remplaçant deux. Un curseur sans parcours commun ralentissait le pod (premier essai : 57,7 µs) : garder le balayage sous 16 membres. Équivalence vérifiée : 60 000 paires de pods tirées au hasard (membres ôtés, ajoutés, réordonnés, trois portées, avec et sans `stored`), 0 patch différent. Reste linéaire par clé changée : `stored.TryGetProperty` (`:312`), à traiter par le même curseur.

### DAT-9 — `DeepCopy` écrit puis relit du JSON : 8 fois le temps d'une copie, et toutes les chaînes en double
- **Où** : `src/Evariops.Kubernetes.Client/KubernetesResources.cs:16` ; absent de `tools/ModelGenerator/Program.cs`
- **Gravité** : haute     **Chemin** : chaud. La documentation impose la copie avant toute modification d'un objet du cache (`docs/guide.md:101`, `docs/runtime.md:81`) : une par passe qui écrit
- **Preuve** : mesuré sur un pod réaliste sans `managedFields` : 26,1 µs et 12 200 o aujourd'hui ; 3,3 µs et 7 152 o pour une copie champ à champ engendrée par script pour les 349 types. Les deux copies de ce pod s'écrivent en JSON à l'octet près (vérifié sur le pod seul, pas sur chaque type)
- **Coût actuel** : sérialisation, analyse, relecture ; 5 048 o de chaînes immuables recopiées pour rien
- **Proposition** : ModelGenerator émet `internal static V1Pod? Copy(V1Pod? value)` par type, `DeepCopy` l'appelle par un membre statique d'interface, avec repli sur le JSON pour les ressources personnalisées tant que leur générateur ne l'émet pas. Chaînes partagées, listes, dictionnaires et `byte[]` copiés :

```csharp
internal static V1OwnerReference? Copy(V1OwnerReference? s) => s is null ? null : new V1OwnerReference
{
    ApiVersion = s.ApiVersion, BlockOwnerDeletion = s.BlockOwnerDeletion, Controller = s.Controller,
    Kind = s.Kind, Name = s.Name, Uid = s.Uid,
};
```
  À préserver, ou à dire : `DeepCopy` promet qu'« un membre que le JSON n'a pas n'est pas copié », et une copie champ à champ copie tout. Aucun modèle généré n'a de membre hors JSON (vérifié par le gabarit) ; une ressource personnalisée peut en avoir, d'où le repli. Coût : du code AOT, élagué pour les types qu'aucun `DeepCopy` n'atteint. Pour un contrôleur qui n'écrit que le statut, copier l'enveloppe et le seul statut coûte 1,4 µs et 2 376 o : une surcharge `CopyForStatus()` mérite d'exister.

### DAT-10 — Deux états identiques passent quand même par deux analyses JSON
- **Où** : `src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:112-127`
- **Gravité** : moyenne     **Chemin** : tiède (`UpdateAsync` optimiste sans changement, `MergePatch.Diff` appelé par l'utilisateur ; `StatusWriter` s'en protège par son hachage)
- **Preuve** : mesuré sur un pod : 25 à 28 µs sur les octets déjà écrits, 0,2 µs avec la comparaison en tête
- **Coût actuel** : un « rien à écrire », cas ordinaire d'une boucle de réconciliation, coûte autant qu'un vrai diff
- **Proposition** : première ligne de `Diff(ReadOnlySpan<byte>, ...)` : `if (original.SequenceEqual(modified)) { return null; }`. Le résultat est le même : des octets égaux sont des états équivalents. Une différence apparaît en général tôt, la comparaison s'arrête là. Seule nuance : l'`ArgumentException` d'une entrée qui n'est pas un objet ne serait plus levée quand les deux côtés sont égaux.

### DAT-11 — Au-delà de 100 Ko, chaque `Diff` reconstruit ses deux analyseurs : 10 fois l'entrée allouée
- **Où** : `src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:32`, `:146-150`
- **Gravité** : moyenne     **Chemin** : tiède, rare
- **Preuve** : mesuré : valeur de 50 Ko ou 150 Ko, 312 o par diff ; valeur de 900 Ko, 9 005 002 o par diff, en grand tas
- **Coût actuel** : un analyseur garde environ 10 o par octet d'entrée ; à deux, ils passent les 2 Mio gardés vers 100 Ko par côté pour un JSON dense, plus loin pour une seule grande chaîne
- **Proposition** : emprunter au budget de processus déjà en place pour les listes (`LargeParsers`) au lieu de rendre les deux au GC. DAT-10 évite en plus le cas sans changement. Risque : partager ce budget avec les listes ; il est déjà borné.

### DAT-12 — `StoredList` retrouve chaque élément changé en relisant toute la liste, plusieurs fois
- **Où** : `src/Evariops.Kubernetes.Client/Patches/StoredList.cs:126-171`
- **Gravité** : moyenne     **Chemin** : tiède (`UpdateAsync` optimiste, webhook de mutation)
- **Preuve** : mesuré, `subjects` d'un `ClusterRoleBinding` dont tous les éléments changent : 10 éléments 36 µs, 100 : 1,6 ms, 400 : 22 ms, 1 600 : 383 ms. Le même diff sans `stored` : 0,7 ms pour 1 600. Liste inversée : 105 ms
- **Coût actuel** : par élément changé, un balayage par équivalence complète, puis deux par identité présente, chacun avec `TryGetProperty`. Cherché à réfuter : début et fin communs sont ôtés avant (`:35-46`), donc un seul élément changé reste linéaire. Le coût vient avec les changements en masse et les réordonnancements
- **Proposition** : une table d'index par identité, bâtie une fois par liste et par identité rencontrée, au premier élément cherché : empreinte de la valeur UTF-8 vers (position, nombre), sur `old` et sur `items`. La règle d'unicité (`count == 1` des deux côtés) devient une lecture. Même table pour « déplacé », empreinte de l'élément entier, confirmée par `Equivalent`. Sous 16 éléments, garder le balayage : pas de table à allouer. Les trois `List<SimdJsonElement>` (`:26-28`) peuvent venir d'`ArrayPool` : 16 o par élément et par liste. Les règles de correspondance, et leur ordre, ne changent pas.

### DAT-13 — L'informeur de métadonnées lit `last-applied-configuration` en entier pour l'ôter ensuite
- **Où** : `src/Evariops.Kubernetes.Client/Models/PartialObjectMetadata.cs:46-50`
- **Gravité** : moyenne     **Chemin** : chaud pour les ressources enfants suivies par leurs seules métadonnées, si elles sont posées par `kubectl apply`
- **Preuve** : mesuré : 1 896 o sans l'annotation, 10 328 o avec, pour un manifeste de 4 Ko
- **Coût actuel** : deux octets de tas par octet d'annotation, à chaque événement. `docs/design.md:162` promet que le cache ne tient pas cette annotation, qui peut contenir un Secret ; elle passe pourtant par une chaîne du tas, qui y reste jusqu'au GC
- **Proposition** : sauter le membre à la lecture. `V1ObjectMeta` a besoin d'un codec qui sait omettre, le même que DAT-1 : un drapeau de lecture (`ReadOptions.MetadataOnly`) qui fait `reader.Skip()` sur `managedFields` et sur cette clé d'`annotations`. Garantie renforcée, aucune perdue. `managedFields` suit le même chemin ici.

### DAT-14 — 98 Ko d'un programme AOT minimal sont des aides identiques, recopiées par type
- **Où** : code émis par le générateur SimdJson pour `Models/Generated/*.g.cs` (`SimdJsonRead0..N`, `SimdJsonWrite0..N`)
- **Gravité** : moyenne     **Chemin** : froid à l'exécution ; taille du binaire, cache d'instructions
- **Preuve** : mesuré. Sources émises : 820 aides, 239 corps distincts (67 copies de l'écriture d'un `bool?`, 57 d'un `int?`, 50 d'une `List<string>`, 15 d'un `Dictionary<string,string>`). Programme AOT net11 qui lit et copie un `V1Pod` : 2 024 008 o, contre 1 213 640 o à vide ; 358 aides n'y ont que 23 corps natifs, 98 267 o redondants. `AotAgent` : 12 964 280 o, et 12 333 496 o avec `IlcFoldIdenticalMethodBodies=true` (−631 Ko, −4,9 %)
- **Coût actuel** : dans `AotAgent`, codecs et aides font 699 Ko de code, plus leurs données GC
- **Proposition** : deux voies, cumulables. Sans attendre SimdJson, poser la propriété dans les exemples et la documenter pour les opérateurs : `<IlcFoldIdenticalMethodBodies>true</IlcFoldIdenticalMethodBodies>`. Elle ne change pas l'exécution, mais une pile d'appels peut nommer une méthode sœur : à dire. À demander à SimdJson : des aides partagées par assembly (`file static class SimdJsonShared`) au lieu d'une copie par type.

### DAT-15 — Chaque propriété écrite embarque son nom deux fois, avec et sans virgule
- **Où** : code émis, par exemple `V1OwnerReference` : `writer.WriteRaw(comma ? ",\"controller\":"u8 : "\"controller\":"u8)`
- **Gravité** : basse     **Chemin** : chaud (un branchement par propriété), et taille
- **Preuve** : IL et carte AOT : 718 littéraux, 44 844 o, pour le seul graphe de `V1Pod`
- **Coût actuel** : environ la moitié des littéraux est redondante
- **Proposition** : à demander à SimdJson : un littéral `,"nom":` et une tranche qui saute la virgule (`literal[(comma ? 0 : 1)..]`), sans branchement. Gain attendu : une vingtaine de Ko par graphe de pod, à mesurer.

### DAT-16 — Un `Dictionary` par petit jeu de labels : 216 octets pour une à trois entrées
- **Où** : `tools/ModelGenerator/Program.cs` (type choisi pour `additionalProperties`), 30 propriétés `Dictionary<string,string>` ou `Dictionary<string,ResourceQuantity>`
- **Gravité** : moyenne     **Chemin** : chaud (labels, annotations, `limits`, `requests`, `nodeSelector` de chaque objet)
- **Preuve** : mesuré : `Dictionary<string,string>` vide 80 o, 1 à 3 entrées 216 o, 8 à 11 entrées 440 o ; `<string,ResourceQuantity>` 264 o pour 1 à 3. Le pod réaliste en a sept, 1 752 o, soit 14 % de son graphe
- **Coût actuel** : deux tableaux, un par entrée et un d'index, et une empreinte de chaîne calculée par clé à la lecture, pour des tables que l'on parcourt ou que l'on interroge une fois
- **Proposition** : un type du projet, `StringMap<TValue> : IDictionary<string, TValue>`, sur un tableau de paires compact avec recherche linéaire, qui bascule sur un `Dictionary` interne au-delà de 16 entrées. Taille calculée : 72 o pour une entrée, 104 pour trois, 184 pour huit ; environ 1 Ko de moins par pod. **Change l'API publique** : à trancher avant 0.1.0, tant que le README annonce que l'API peut bouger. `ConfigMap.data` et `Secret.data`, grandes tables, gardent `Dictionary`. À demander à SimdJson : lire dans un type qui offre `Add(string, T)` et une capacité.

### DAT-17 — Le générateur de modèles délègue le codec, et avec lui tout ce qui coûte
- **Où** : `tools/ModelGenerator/Program.cs` (émission de `[SimdJsonSerializable]`)
- **Gravité** : moyenne (conception)     **Chemin** : chaud par ses effets
- **Preuve** : DAT-1, 2, 7, 9, 13 et 14 ont la même cause : le codec vient d'un générateur généraliste, qui ne connaît ni les membres à sauter, ni les chaînes répétées, ni la copie
- **Coût actuel** : des besoins propres à Kubernetes attendent les versions d'une dépendance externe (FR-3 par exemple)
- **Proposition** : ModelGenerator connaît déjà chaque type et chaque membre ; il peut émettre lui-même `ISimdJsonSerializable<T>`. Vérifié : un type qui l'implémente à la main, sans l'attribut, est appelé par les autres sans changement (prototype de DAT-1 et DAT-2, compilé avec les 349 modèles). Les aides partagées tiennent dans un seul fichier du dépôt. Risque : un codec de plus à tenir ; le garder par un test qui compare les deux sur le corpus existant. Les ressources personnalisées gardent le générateur SimdJson.

### DAT-18 — Petits coûts, froids ou bornés
- **Où** : voir chaque ligne
- **Gravité** : basse     **Chemin** : froid ou tiède
- **Preuve** : lecture, sauf mention
- **Constats** :
  - `MergePatch.cs:75-77` et `:135` : 376 o par diff gardé (mesuré) : deux `PooledBufferWriter` de 32 o, un `ArrayBufferWriter` de 32 o et son tableau de 280 o, retenu en entier par un patch qui en occupe souvent 80. Un tampon du thread et une copie exacte ramènent le diff sur octets de 312 à 88 o (mesuré sur le prototype de DAT-8).
  - `MergePatch.cs:178` : `t_othersStatus`, un `[ThreadStatic]`, relu pour chaque membre de `status`. Le passer dans un `ref struct` de contexte avec `scope` et `resourceVersion`.
  - `JsonPointer.cs:29-63` : un `StringBuilder` nourri caractère par caractère. `string.Concat` quand rien n'est à échapper, `string.Create` sinon. Aucun appelant dans `src/` : c'est l'API offerte aux utilisateurs, à froid.
  - `JsonPatchBuilder.cs:21` : 64 o par patch, budget connu de `docs/performance.md`. Un `ref struct` interne pour les deux appelants du client (`KubernetesApi.Optimistic.cs:83`, `Finalizers.cs:127`) y mènerait à 0.
  - `JsonPatchBuilder.cs:99` : `Build()` copie : voulu, le patch survit au constructeur.
  - `KubernetesPatch.cs` : un `readonly record struct` fait émettre `Equals`, `GetHashCode` et `ToString` que rien n'appelle ; l'élagage AOT les ôte.
  - `ModelGenerator/Program.cs` : `_ = hasName;` est un reste ; `Literal` alloue une chaîne par caractère. Outil lancé à la main, sans effet sur le produit.

### DAT-19 — `YamlReader` recompte les lignes depuis le début à chaque nœud de flux : 5 s pour 800 Ko de JSON

> **Corrigé depuis** : `YamlReader.Lines` tient la ligne courante. 258 Ko de JSON, un élément par ligne : 172 → 8,9 ms. Les allocations par caractère, à part, ne sont pas traitées.
- **Où** : `src/Evariops.Kubernetes.Client/Yaml/YamlReader.cs:763` (`LineAt`), appelé en `:768`, `:786`, `:804`, `:869`
- **Gravité** : moyenne     **Chemin** : froid (kubeconfig au démarrage, manifestes), mais quadratique
- **Preuve** : mesuré, une liste JSON d'un élément par ligne : 5 Ko 1,6 ms ; 50 Ko 21 ms ; 203 Ko 338 ms ; 821 Ko 5,1 s. Le même contenu en blocs : 77 ms pour 773 Ko, linéaire
- **Coût actuel** : `text.AsSpan(0, position).Count('\n')` pour chaque scalaire, clé et collection, afin de porter un numéro de ligne. Un kubeconfig en JSON reste sous 10 Ko et n'en souffre pas ; un jeu de CRD exporté en JSON, si
- **Proposition** : tenir la ligne courante en avançant. La position ne recule jamais : garder `(_countedTo, _line)` dans le lecteur et ne compter que `text.AsSpan(_countedTo, position - _countedTo)`. `ReadPlainFlow` demande la ligne de `start` après avoir avancé : la prendre avant la boucle. Numéros d'erreur inchangés. Prototype mesuré sur 267 Ko : 540 ms contre 6,3 (×86), mêmes nœuds et mêmes numéros de ligne
- **Allocations, à part** : 49 o par caractère en blocs. `IsBlank` (`:273`) alloue un `Trim` par ligne et par appel, `Content` et `Scan` relisent chaque ligne deux à quatre fois (`:310-316`, `:345-350`), `CheckKey` (`:693`) alloue un `YamlScalar` par clé, chaque dictionnaire a son `HashSet` (`:332`, `:782`). Des `ReadOnlySpan<char>` sur le texte d'origine, au lieu de sous-chaînes, en ôteraient l'essentiel. Gravité basse : 235 Ko pour un fichier de 4,6 Ko, une fois au démarrage.

### DAT-20 — Lire une date appelle six fois l'analyseur d'entiers général
- **Où** : `src/Evariops.Kubernetes.Client/Models/Rfc3339.cs:23-24`, `:134-135`
- **Gravité** : basse     **Chemin** : chaud (8 dates dans le pod type)
- **Preuve** : mesuré : 58 ns contre 17 pour `2026-12-19T10:00:00Z`, 65 contre 21 avec les microsecondes. 500 000 dates, dont un quart abîmées : le prototype n'accepte rien que le code actuel refuse, et rend le même instant
- **Coût actuel** : `Utf8Parser.TryParse` par champ de deux chiffres, puis deux contrôles de signe
- **Proposition** : deux chiffres se lisent par `uint a = (uint)(t[i] - '0'), b = (uint)(t[i + 1] - '0')`, valides si `a <= 9 && b <= 9`. Le reste de la méthode ne change pas (décalages, seconde 60). Gain : environ 0,3 µs par pod lu, 2 à 3 %. À l'écriture (`:101-112`, 45 à 70 ns), `utc.Year`, `Month` et `Day` refont chacun le calcul du calendrier : `utc.GetDate(out y, out m, out d)` n'est pas public, `Deconstruct` l'est et le fait une fois.

## Challengé et conservé

- **Listes et dictionnaires lus à la taille exacte** : le codec prend `GetArrayLength()` et `GetPropertyCount()` avant d'allouer. Aucune croissance de `List<T>`, aucun rehachage.
- **Aiguillage des noms** par longueur puis par mots de 8 octets : pas de table, pas d'empreinte, pas de comparaison octet à octet avant 16 caractères. Rien à gagner ici.
- **Membres inconnus** : `reader.Skip()` est en temps constant, la bande connaît la fin de chaque valeur.
- **`IntOrString`** : 16 o, référence puis entier, sans trou exploitable ; la chaîne sert de discriminant. Coder l'entier dans une chaîne partagée ne gagnerait que 8 o sur 11 propriétés.
- **`ResourceQuantity` en `decimal`** (24 o avec son format) : un `long` et une échelle tiendraient en 16 o, mais réduiraient la plage de `Value`, un `decimal` public. DAT-4 garde la représentation et corrige le calcul.
- **`stackalloc` pour écrire une quantité ou une date** : 40 et 27 o, bornés, zéro allocation mesurée.
- **Analyseurs ôtés de leur case pendant l'usage** (`MergePatch.cs:112-115`) : protège d'une réentrance ; coût, trois lectures `[ThreadStatic]` par diff.
- **`JsonPatchBuilder` sur tampon loué**, `Written()` sans copie pour l'envoi interne : juste.
- **Listes remplacées entières** dans un merge patch : c'est la RFC 7386. `StoredList` y remet ce que le modèle ignore ; le principe est bon, seule la recherche coûte (DAT-12).
- **`BuiltInResources.All`** racine 35 descripteurs, mais seulement si on l'appelle : seul `FakeApiServer` le fait, l'élagage AOT l'ôte ailleurs.
- **Égalité entre modèles** : il n'en est engendré aucune, et rien ne la demande ; les comparaisons passent par le JSON ou `resourceVersion`.
- **Accesseurs et constructeurs engendrés** (3 543 et 573 méthodes, 39 Ko d'IL) : triviaux, intégrés par le JIT comme par l'AOT.
- **`tools/ModelGenerator`** : `JsonDocument` et LINQ y sont permis, l'outil n'est pas livré et ne tourne qu'à la mise à jour de l'API.

## Couverture

« gabarit » : fichier non lu ligne à ligne. Un script l'a comparé en entier au gabarit des modèles (en-tête, attributs, propriétés automatiques ; types de propriété relevés) et l'a trouvé conforme. « code » : chaque ligne de code lue, commentaires XML repris de l'OpenAPI filtrés.

| Fichier | Lignes | Lu | Constats |
|---|--:|---|---|
| `src/Evariops.Kubernetes.Client/Models/IntOrString.cs` | 97 | intégral | conservé |
| `src/Evariops.Kubernetes.Client/Models/KubeTime.cs` | 83 | intégral | DAT-6, DAT-20 |
| `src/Evariops.Kubernetes.Client/Models/MicroTime.cs` | 83 | intégral | DAT-6, DAT-20 |
| `src/Evariops.Kubernetes.Client/Models/PartialObjectMetadata.cs` | 95 | intégral | DAT-13 |
| `src/Evariops.Kubernetes.Client/Models/RawJson.cs` | 94 | intégral | DAT-3 |
| `src/Evariops.Kubernetes.Client/Models/ResourceQuantity.cs` | 402 | intégral | DAT-4, DAT-5 |
| `src/Evariops.Kubernetes.Client/Models/Rfc3339.cs` | 148 | intégral | DAT-20 |
| `src/Evariops.Kubernetes.Client/Models/V1PartialObjectMetadata.cs` | 53 | intégral | DAT-1, DAT-13 |
| `src/Evariops.Kubernetes.Client/Patches/JsonPatchBuilder.cs` | 184 | intégral | DAT-18 |
| `src/Evariops.Kubernetes.Client/Patches/JsonPointer.cs` | 64 | intégral | DAT-18 |
| `src/Evariops.Kubernetes.Client/Patches/KubernetesPatch.cs` | 33 | intégral | DAT-18 |
| `src/Evariops.Kubernetes.Client/Patches/MergePatch.cs` | 365 | intégral | DAT-8, DAT-10, DAT-11, DAT-18 |
| `src/Evariops.Kubernetes.Client/Patches/StoredList.cs` | 188 | intégral | DAT-12 |
| `src/Evariops.Kubernetes.Client/Yaml/YamlReader.cs` | 983 | intégral | DAT-19 |
| `tools/ModelGenerator/Program.cs` | 658 | intégral | DAT-7, DAT-9, DAT-16, DAT-17, DAT-18 |
| `tools/ModelGenerator/ModelGenerator.csproj` | 10 | intégral | rien |
| `tools/ModelGenerator/roots.txt` | 50 | intégral | rien |
| `tools/ModelGenerator/packages.lock.json` | 6 | intégral | rien |
| `tools/openapi/v1.38.0/swagger.json` | 107625 | **non lu** : donnée publiée par Kubernetes, entrée du générateur | sans objet |
| `Models/Generated/Admissionregistrationv1ServiceReference.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Admissionregistrationv1WebhookClientConfig.g.cs` | 49 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Apiextensionsv1ServiceReference.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Apiextensionsv1WebhookClientConfig.g.cs` | 49 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Authorizationv1Condition.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/BuiltInResources.g.cs` | 49 | intégral | conservé |
| `Models/Generated/Corev1Event.g.cs` | 138 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Corev1EventSeries.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Corev1ResourceClaim.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Eventsv1Event.g.cs` | 138 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Eventsv1EventSeries.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Rbacv1Subject.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/Storagev1TokenRequest.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AWSElasticBlockStoreVolumeSource.g.cs` | 46 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Affinity.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AggregationRule.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AppArmorProfile.g.cs` | 33 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AttachedVolume.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AuditAnnotation.g.cs` | 40 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AuthorizationOptions.g.cs` | 26 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AzureDiskVolumeSource.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AzureFilePersistentVolumeSource.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1AzureFileVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CSIDriver.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CSIDriverSpec.g.cs` | 154 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CSIPersistentVolumeSource.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CSIVolumeSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Capabilities.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CephFSPersistentVolumeSource.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CephFSVolumeSource.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CertificateSigningRequest.g.cs` | 60 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CertificateSigningRequestCondition.g.cs` | 68 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CertificateSigningRequestSpec.g.cs` | 118 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CertificateSigningRequestStatus.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CgroupOptions.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CinderPersistentVolumeSource.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CinderVolumeSource.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ClientIPConfig.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ClusterRole.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ClusterRoleBinding.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ClusterTrustBundleProjection.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Condition.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConditionsAwareDecision.g.cs` | 60 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConditionsMap.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConfigMap.g.cs` | 61 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConfigMapEnvSource.g.cs` | 32 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConfigMapKeySelector.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConfigMapNodeConfigSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConfigMapProjection.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ConfigMapVolumeSource.g.cs` | 53 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Container.g.cs` | 198 | gabarit | DAT-7 |
| `Models/Generated/V1ContainerExtendedResourceRequest.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerImage.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerPort.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerResizePolicy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerRestartRule.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerRestartRuleOnExitCodes.g.cs` | 33 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerState.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerStateRunning.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerStateTerminated.g.cs` | 65 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerStateWaiting.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerStatus.g.cs` | 123 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ContainerUser.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ControllerRevision.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceColumnDefinition.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceConversion.g.cs` | 31 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceDefinition.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceDefinitionCondition.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceDefinitionNames.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceDefinitionSpec.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceDefinitionStatus.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceDefinitionVersion.g.cs` | 79 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceSubresourceScale.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceSubresourceStatus.g.cs` | 17 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceSubresources.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1CustomResourceValidation.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DaemonEndpoint.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DaemonSet.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DaemonSetCondition.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DaemonSetSpec.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DaemonSetStatus.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DaemonSetUpdateStrategy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DeleteOptions.g.cs` | 72 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Deployment.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DeploymentCondition.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DeploymentSchedulingConfiguration.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DeploymentSpec.g.cs` | 81 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DeploymentStatus.g.cs` | 81 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DeploymentStrategy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DownwardAPIProjection.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DownwardAPIVolumeFile.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1DownwardAPIVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EmptyDirVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EnvFromSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EnvVar.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EnvVarSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EphemeralContainer.g.cs` | 209 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EphemeralVolumeSource.g.cs` | 29 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EventSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Eviction.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1EvictionResponder.g.cs` | 36 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ExecAction.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ExpressionWarning.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ExternalDocumentation.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ExtraNodeAllocatableResource.g.cs` | 69 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FCVolumeSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FieldSelectorAttributes.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FieldSelectorRequirement.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FileKeySelector.g.cs` | 46 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FlexPersistentVolumeSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FlexVolumeSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1FlockerVolumeSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1GCEPersistentDiskVolumeSource.g.cs` | 46 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1GRPCAction.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1GitRepoVolumeSource.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1GlusterfsPersistentVolumeSource.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1GlusterfsVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HTTPGetAction.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HTTPHeader.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HTTPIngressPath.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HTTPIngressRuleValue.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HostAlias.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HostIP.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1HostPathVolumeSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IPBlock.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ISCSIPersistentVolumeSource.g.cs` | 93 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ISCSIVolumeSource.g.cs` | 93 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ImageVolumeSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ImageVolumeStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Ingress.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressBackend.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressLoadBalancerIngress.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressLoadBalancerStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressPortStatus.g.cs` | 40 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressRule.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressServiceBackend.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressSpec.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1IngressTLS.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1JSONSchemaProps.g.cs` | 359 | code | DAT-3, DAT-7 |
| `Models/Generated/V1KeyToPath.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LabelSelector.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LabelSelectorAttributes.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LabelSelectorRequirement.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Lease.g.cs` | 47 | intégral | DAT-14, DAT-15 |
| `Models/Generated/V1LeaseSpec.g.cs` | 65 | intégral | DAT-6 |
| `Models/Generated/V1Lifecycle.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LifecycleHandler.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LinuxContainerUser.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ListMeta.g.cs` | 53 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LoadBalancerIngress.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LoadBalancerStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LocalObjectReference.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1LocalVolumeSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ManagedFieldsEntry.g.cs` | 65 | intégral | DAT-1 |
| `Models/Generated/V1MatchCondition.g.cs` | 40 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1MatchResources.g.cs` | 87 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ModifyVolumeStatus.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1MutatingWebhook.g.cs` | 149 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1MutatingWebhookConfiguration.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NFSVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NamedConditionsAwareDecision.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NamedRuleWithOperations.g.cs` | 64 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Namespace.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NamespaceCondition.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NamespaceSpec.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NamespaceStatus.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NetworkPolicy.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NetworkPolicyEgressRule.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NetworkPolicyIngressRule.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NetworkPolicyPeer.g.cs` | 41 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NetworkPolicyPort.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NetworkPolicySpec.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Node.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeAddress.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeAffinity.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeCondition.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeConfigSource.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeConfigStatus.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeDaemonEndpoints.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeFeatures.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodePodPreemptionPolicy.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeRuntimeHandler.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeRuntimeHandlerFeatures.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeSelector.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeSelectorRequirement.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeSelectorTerm.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeSpec.g.cs` | 72 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeStatus.g.cs` | 114 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeSwapStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NodeSystemInfo.g.cs` | 100 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1NonResourceAttributes.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ObjectFieldSelector.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ObjectMeta.g.cs` | 135 | intégral | DAT-1, DAT-2, DAT-6 |
| `Models/Generated/V1ObjectReference.g.cs` | 65 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1OwnerReference.g.cs` | 58 | intégral | DAT-2, DAT-15 |
| `Models/Generated/V1ParamKind.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ParamRef.g.cs` | 62 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolume.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeClaim.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeClaimCondition.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeClaimSpec.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeClaimStatus.g.cs` | 114 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeClaimTemplate.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeClaimVolumeSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeSpec.g.cs` | 265 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PersistentVolumeStatus.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PhotonPersistentDiskVolumeSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Pod.g.cs` | 54 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodAffinity.g.cs` | 30 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodAffinityTerm.g.cs` | 58 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodAntiAffinity.g.cs` | 30 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodCertificateProjection.g.cs` | 98 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodCondition.g.cs` | 65 | code | DAT-6 |
| `Models/Generated/V1PodDNSConfig.g.cs` | 37 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodDNSConfigOption.g.cs` | 30 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodDisruptionBudget.g.cs` | 54 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodDisruptionBudgetSpec.g.cs` | 52 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodDisruptionBudgetStatus.g.cs` | 73 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodExtendedResourceClaimStatus.g.cs` | 30 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodIP.g.cs` | 23 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodOS.g.cs` | 23 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodReadinessGate.g.cs` | 23 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodResourceClaim.g.cs` | 51 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodResourceClaimStatus.g.cs` | 34 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodSchedulingGate.g.cs` | 23 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodSchedulingGroup.g.cs` | 23 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodSecurityContext.g.cs` | 121 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodSpec.g.cs` | 346 | code | DAT-7 |
| `Models/Generated/V1PodStatus.g.cs` | 178 | code | DAT-7 |
| `Models/Generated/V1PodTemplateSpec.g.cs` | 30 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PodVolumeStatus.g.cs` | 37 | code | DAT-14, DAT-15 |
| `Models/Generated/V1PolicyRule.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PortStatus.g.cs` | 40 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PortworxVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Preconditions.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1PreferredSchedulingTerm.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Probe.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ProjectedVolumeSource.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1QuobyteVolumeSource.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RBDPersistentVolumeSource.g.cs` | 72 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RBDVolumeSource.g.cs` | 72 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ResourceAttributes.g.cs` | 79 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ResourceFieldSelector.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ResourceHealth.g.cs` | 45 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ResourceRequirements.g.cs` | 41 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ResourceStatus.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Role.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RoleBinding.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RoleRef.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RollingUpdateDaemonSet.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RollingUpdateDeployment.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RollingUpdateStatefulSetStrategy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1RuleWithOperations.g.cs` | 57 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SELinuxOptions.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Scale.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ScaleIOPersistentVolumeSource.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ScaleIOVolumeSource.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ScaleSpec.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ScaleStatus.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SeccompProfile.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Secret.g.cs` | 68 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecretEnvSource.g.cs` | 32 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecretKeySelector.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecretProjection.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecretReference.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecretVolumeSource.g.cs` | 53 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecurityContext.g.cs` | 107 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecurityProfileOCI.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SecurityProfileOCIBase.g.cs` | 32 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SelectableField.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SelfSubjectReview.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SelfSubjectReviewStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Service.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ServiceAccount.g.cs` | 61 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ServiceAccountTokenProjection.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ServiceBackendPort.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ServicePort.g.cs` | 67 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ServiceSpec.g.cs` | 162 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ServiceStatus.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SessionAffinityConfig.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ShardInfo.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SleepAction.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSet.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSetCondition.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSetOrdinals.g.cs` | 26 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSetPersistentVolumeClaimRetentionPolicy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSetSpec.g.cs` | 93 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSetStatus.g.cs` | 86 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatefulSetUpdateStrategy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Status.g.cs` | 72 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatusCause.g.cs` | 41 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StatusDetails.g.cs` | 58 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StorageClass.g.cs` | 91 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StorageOSPersistentVolumeSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1StorageOSVolumeSource.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SubjectAccessReview.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SubjectAccessReviewSpec.g.cs` | 65 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1SubjectAccessReviewStatus.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Sysctl.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TCPSocketAction.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Taint.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Toleration.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TopologySelectorLabelRequirement.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TopologySelectorTerm.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TopologySpreadConstraint.g.cs` | 83 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TypeChecking.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TypedLocalObjectReference.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1TypedObjectReference.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1UnconditionalDecision.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1UserInfo.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingAdmissionPolicy.g.cs` | 54 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingAdmissionPolicyBinding.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingAdmissionPolicyBindingSpec.g.cs` | 62 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingAdmissionPolicySpec.g.cs` | 84 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingAdmissionPolicyStatus.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingWebhook.g.cs` | 136 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidatingWebhookConfiguration.g.cs` | 47 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Validation.g.cs` | 69 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1ValidationRule.g.cs` | 96 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Variable.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1Volume.g.cs` | 284 | gabarit | DAT-7 |
| `Models/Generated/V1VolumeAttachment.g.cs` | 56 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeAttachmentSource.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeAttachmentSpec.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeAttachmentStatus.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeAttributesClass.g.cs` | 56 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeDevice.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeError.g.cs` | 39 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeHealthCondition.g.cs` | 43 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeHealthStatus.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeMount.g.cs` | 80 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeMountStatus.g.cs` | 51 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeNodeAffinity.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeProjection.g.cs` | 76 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeResourceRequirements.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VolumeStatus.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1VsphereVirtualDiskVolumeSource.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WebhookConversion.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WeightedPodAffinityTerm.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WindowsSecurityContextOptions.g.cs` | 44 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupAllDisruptionMode.g.cs` | 17 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupBasicSchedulingPolicy.g.cs` | 17 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupDisruptionMode.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupGangSchedulingPolicy.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupResourceClaim.g.cs` | 37 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupSchedulingConstraints.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupSchedulingPolicy.g.cs` | 30 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadPodGroupSingleDisruptionMode.g.cs` | 17 | gabarit | DAT-14, DAT-15 |
| `Models/Generated/V1WorkloadTopologyConstraint.g.cs` | 23 | gabarit | DAT-14, DAT-15 |
