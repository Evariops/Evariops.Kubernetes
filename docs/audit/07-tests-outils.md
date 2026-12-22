# Lot 07 — Tests, bancs, samples, outils, CI

> En cours : lecture et mesures en cours ; les constats « lecture » ci-dessous attendent leur preuve.

## Constats

### TOU-1 — Les budgets d'allocation ne mesurent que des requêtes qui se terminent de façon synchrone
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs:54-71`, `Measure.cs:78-93`
- **Gravité** : haute     **Chemin** : chaud
- **Preuve** : lecture (mesure en cours)
- `StaticHandler` répond par `Task.FromResult`, `Measure.Synchronously` refuse tout ce qui ne s'est pas terminé dans l'appel. En production, chaque requête HTTP se termine sur un autre thread : boîtes de machines à états et `Task` de promesse de toute la chaîne ne sont comptées nulle part.

### TOU-2 — La division entière des budgets « 0 B » cache jusqu'à un octet par opération
- **Où** : `tests/Evariops.Kubernetes.Allocations.Tests/Measure.cs:28`, `WatchAllocationTests.cs:71`
- **Gravité** : moyenne     **Chemin** : chaud
- **Preuve** : lecture (sonde en cours)

### TOU-3 — Les chemins chauds sans budget
### TOU-4 — « L'objet » n'a pas de budget
### TOU-5 — Budgets plus larges que la mesure
### TOU-6 — Aucun banc de débit ni de contention
### TOU-7 — `bench/profiles` : régression CPU de ×2 acceptée, flux de meilleur cas
### TOU-8 — Samples AOT : réglages absents
### TOU-9 — Samples : une application du ConfigMap à chaque passe
### TOU-10 — CI : la solution entière compilée pour deux cadres dans chacun des deux jobs `test`
### TOU-11 — CI : `consume` refait les paquets que `checks` vient de faire
### TOU-12 — Tests lents : attentes réelles
### TOU-13 — Analyse de performance CA18xx éteinte
### TOU-14 — Chiffres de la documentation dépassés

## Challengé et conservé

## Couverture
