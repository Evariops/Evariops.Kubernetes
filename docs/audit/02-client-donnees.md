# Lot 02 — Client : données

> En cours d'alimentation : constats inscrits au fil de la lecture, synthèse d'en-tête à la fin.

## Constats

### DAT-1 — `managedFields` est matérialisé à chaque événement et à chaque élément de liste, puis jeté
- **Où** : `src/Evariops.Kubernetes.Client/Models/Generated/V1ObjectMeta.g.cs:77` (membre `ManagedFields`), `src/Evariops.Kubernetes.Client/Models/RawJson.cs:55-58`, jeté dans `src/Evariops.Kubernetes.Client/Informers/InformerCore.cs:593`
- **Gravité** : haute     **Chemin** : chaud (par événement de watch et par élément de LIST)
- **Preuve** : mesuré, .NET 11, pod réaliste de 7 007 o de JSON dont 2 741 o de `managedFields` (2 entrées)

| Lecture d'un `V1Pod` | Octets alloués | Temps (ratio) |
|---|--:|--:|
| tel que l'API server l'envoie | 21 208 | 1,64 |
| le même sans `managedFields` | 12 168 | 1 |

- **Coût actuel** : 9 040 o et environ 39 % du temps de lecture par événement, pour un arbre que l'informer annule aussitôt (`KeepManagedFields` est faux par défaut).
- *(proposition et mesure de l'après : en cours)*
