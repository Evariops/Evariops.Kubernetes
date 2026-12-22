# Lot 06 : Hosting et Testing

> **En cours d'écriture.** Les 28 fichiers sont lus en entier ; les mesures s'ajoutent au fil de l'eau. Un constat non prouvé porte la mention « lecture ».

## Constats

### HOS-1 — Premier démarrage : 2 à 3 s de sommeil pour une CRD servie en 26 à 43 ms
- **Où** : `src/Evariops.Kubernetes/Operators/CrdInstaller.cs:20`, `:89-154`, `:222-226` ; `src/Evariops.Kubernetes.Hosting/Operator.cs:347-354` (`AddInformer`)
- **Gravité** : moyenne     **Chemin** : froid (première installation), mais c'est lui que mesure `docs/performance.md:49`
- **Preuve** : mesuré, vrai serveur d'API v1.38.0, `AotOperator` en AOT.

### TST-1 — [BUG] Une liste paginée perd ou répète des objets quand un namespace en préfixe un autre
- **Où** : `src/Evariops.Kubernetes.Testing/FakeApiServer.Handlers.cs:108-154`, `FakeTypes.cs:170-182`
- **Preuve** : reproduit (namespaces `shop`, `shop-staging`, `shop1` ; 4 objets) : `Limit=1` rend 2 objets, `Limit=2` en rend 6, `Limit=3` en rend 5.
