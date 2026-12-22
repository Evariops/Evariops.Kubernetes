# Audit de performance

> **Statut : en cours.** Ce rapport est alimenté au fil de la lecture. La synthèse et les priorités viennent à la fin, une fois les
> constats des lots vérifiés.

Commit audité : `366e997`. Date : 2026-12-22.

## Les lots

| # | Lot | Périmètre | Rapport | État |
|---|---|---|---|---|
| 1 | Client : transport et informers | `Client/*.cs`, `Authentication`, `Internal`, `Diagnostics`, `Informers`, `Watch` | [01](01-client-transport.md) | **terminé** |
| 2 | Client : données | `Client/Models` (générés compris), `Patches`, `Yaml`, `tools/ModelGenerator` | [02](02-client-donnees.md) | **terminé** |
| 3 | Moteur opérateur | `Evariops.Kubernetes/Operators`, `Internal`, `Diagnostics` | [03](03-operateurs.md) | **terminé** |
| 4 | Coordination et périphérie | `Coordination`, `Certificates`, `Pods`, `Admission`, racine du paquet | [04](04-coordination.md) | **terminé** |
| 5 | Manifests, générateurs, analyseurs | `Manifests`, `SourceGeneration`, `Client.SourceGeneration` | [05](05-generateurs.md) | **terminé** |
| 6 | Hosting et Testing | `Evariops.Kubernetes.Hosting`, `Evariops.Kubernetes.Testing` | [06](06-hosting-testing.md) | **terminé** |
| 7 | Tests, bancs, samples, outils, CI | `tests`, `bench`, `samples`, `tools`, `.github`, configuration de build | [07](07-tests-outils.md) | en cours |

## Méthode

- **Lecture** intégrale des fichiers écrits à la main. Les modèles générés (`Models/Generated`, 17 847 lignes) sont audités par leur
  générateur, par leur IL et par mesure, puisqu'ils sortent tous des mêmes gabarits.
- **IL** : les quatre assemblies livrées sont désassemblées en `net11.0` Release (585 989 lignes).
- **Mesure** : octets par `GC.GetAllocatedBytesForCurrentThread()`, déterministes ; temps au meilleur de plusieurs séries, donnés en
  ratio avant/après. La machine est un conteneur partagé de 4 cœurs : les temps absolus n'ont pas de valeur de référence.
- **Outils** : SDK 11.0.100, runtimes 10.0.16 et 11.0.0, `ilspycmd` 11.3. Compilation avec `NuGetAudit=false` : le flux GitHub Packages
  privé n'est pas joignable d'ici. Aucun autre écart avec la configuration du dépôt.

Chaque constat dit comment il est établi : **mesuré**, **IL** ou **lecture**.

## Point de départ, mesuré

Les budgets de `tests/Evariops.Kubernetes.Allocations.Tests` sont reproduits et confirment `docs/performance.md`.

| Opération | .NET 11.0.0 | .NET 10.0.16 |
|---|--:|--:|
| File : ajout, prise, fin d'une clé connue | 0 B | 0 B |
| Passe inactive, les deux modèles | 0 B | 0 B |
| Événement `MODIFIED` lu, hors objet | 0 B | 0 B |
| `BOOKMARK` lu | 40 B | 40 B |
| `GET V1Pod`, hors plancher HTTP et objet | 1 224 B | 1 216 B |
| `PATCH V1Lease`, hors plancher et objet | 1 552 B | 1 544 B |
| Patch de fusion gardé | 376 B | 376 B |
| Page de liste, par octet lu (100 Ko et 1 Mo) | 4,23 B | 4,23 B |
| Page de liste de 4 Mo, par octet lu (parseur hors budget) | 12,63 B | 12,63 B |

## Synthèse

*À venir.*
