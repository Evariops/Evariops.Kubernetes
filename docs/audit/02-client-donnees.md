# Lot 02 — Client : données

> En cours d'alimentation : constats inscrits au fil de la lecture, synthèse d'en-tête à la fin.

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
- **Preuve** : mesuré : 880 à 1 380 ns pour écrire `1`, `100m`, `1k` ou `5e3`, environ 300 ns pour `512Mi`, 40 à 230 ns pour lire. Le pod type en porte 8 : l'écriture de ses quantités pèse plusieurs microsecondes dans une copie qui en prend 24
- **Coût actuel** : 0 o alloué, mais le calcul le plus cher de tout le codec
- *(prototype vérifié, ratios en cours de mesure)*

### DAT-5 — [BUG] `ResourceQuantity` lit des valeurs qu'il ne sait pas écrire : `OverflowException`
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
