# Prototypes

Des preuves, pas des livraisons : ils montrent que la correction proposée tient et passe les tests. Tous s'appliquent sur `366e997` avec
`git apply`.

Depuis la correction des 14 bogues, les deux patches de la file (`ope-*`) ne s'appliquent plus tels quels : OPE-1 a changé la même ligne.

| Patch | Constats | Ce qui a été vérifié |
|---|---|---|
| [`ope-1-2-timer.patch`](ope-1-2-timer.patch) | OPE-1, OPE-2 | `Evariops.Kubernetes.Tests` : 493 réussis, 3 ignorés |
| [`ope-3-5-6-work-queue.patch`](ope-3-5-6-work-queue.patch) | OPE-1, 2, 3, 5, 6 : la file réécrite, API identique | la même suite, même résultat ; remplace le patch précédent |
| [`coo-3-5-8.patch`](coo-3-5-8.patch) | COO-3, COO-5, COO-8 | avec les autres, ci-dessous |
| [`hos-1-6-tst-2-3.patch`](hos-1-6-tst-2-3.patch) | HOS-1, HOS-6, TST-2, TST-3 | avec les autres, ci-dessous ; HOS-1 aussi contre un vrai API server 1.38.0 |

**Ensemble.** Les trois derniers appliqués à la fois, avec l'async du runtime (TOU-15), en `net11.0` :

| Suite | Résultat |
|---|---|
| `Evariops.Kubernetes.Tests` | 493 réussis, 0 échec, 3 ignorés (`helm` absent) |
| `Evariops.Kubernetes.Client.Tests` | 325 réussis, 0 échec |
| `Evariops.Kubernetes.Hosting.Tests` | 27 réussis, 0 échec |
| `Evariops.Kubernetes.Allocations.Tests` | 20 réussis, **1 échec attendu** |

L'échec est `A_renewal_costs_the_clients_replace_and_nothing_more` : un renouvellement coûte maintenant 192 B de **moins** qu'un `ReplaceAsync`
ordinaire (COO-8), et le test exige un écart d'au moins 0. C'est sa borne basse qui est à revoir.

**Avant d'intégrer** : COO-4 est corrigé depuis, et `coo-3-5-8.patch` touche le même code : le rejouer avec le test
`A_certificate_not_valid_yet_is_taken_once_it_is`. `hos-1-6-tst-2-3.patch` a été compilé sans `TreatWarningsAsErrors`, et porte des membres marqués `PROTOTYPE`, dont une
option publique (`InformerOptions.StartAfter`) à rendre interne. Rien n'a été essayé en `net10.0` ni par `Contract.Tests`.
