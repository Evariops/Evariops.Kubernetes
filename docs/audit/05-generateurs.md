# Lot 05 — Manifests, générateurs, analyseurs

> **En cours** : lecture intégrale faite (29 fichiers) ; mesures d'incrémentalité, de coût des analyseurs et du code émis en cours. Les constats
> ci-dessous marqués « lecture » attendent leur preuve.

## Constats (premier jet)

- `CustomResourceDefinitionGenerator` : la transformation complète (schémas, XML de documentation) semble rejouée à chaque frappe ; `LocationInfo` dans
  le modèle ; `Collect()` global. À mesurer.
- `WallClockAnalyzer` : `ToDisplayString()` sur chaque appel statique, propriété statique et création d'objet de la compilation. À mesurer.
- `CancellationAnalyzer` : analyse de flot de contrôle avant le test, bien moins cher, du type attrapé. À mesurer.
- `VerdictSwitchAnalyzer` : parcours de tous les types et membres de l'assembly dès le premier `switch`, quel qu'en soit le type. À mesurer.
- `CrdComparison` : `IgnoreDescriptions` semble ignorer aussi un membre nommé `description`. À reproduire.
