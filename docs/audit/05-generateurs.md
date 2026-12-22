# Lot 05 — Manifests, générateurs, analyseurs

> **La sortie des générateurs est bien mise en cache ; leur travail, non.** À chaque frappe, où qu'elle soit, le schéma complet de chaque CRD est
> recalculé puis jeté parce qu'il est égal au précédent : 2,3 Mio alloués par frappe pour un CRD de 70 membres, 11,6 Mio pour cinq, et 27 Mio
> pour un seul CRD qui embarque un `V1PodTemplateSpec` quand la documentation des références est chargée, comme dans un IDE. L'API de Roslyn impose de
> recalculer ; la moitié du premier coût et 93 % du dernier, eux, sont évitables (copies modifiées, mesurées, sortie comparée). Tout ce coût est dans le compilateur et l'IDE : **rien de ce lot n'est sur un chemin chaud de la bibliothèque.**
> À l'exécution, `Manifests/` est froid (verbe `generate`, tests de dérive), mais `CrdComparison` contient **deux défauts de justesse** qui comptent
> plus que ses allocations : un manifeste comparé à lui-même peut être déclaré en dérive, et une rupture de schéma peut passer inaperçue.

**Méthode.** Hôte maison sur le Roslyn du SDK 11.0.100, `trackIncrementalGeneratorSteps: true`, 5 CRD synthétiques de 70 membres sauf mention
contraire. Les octets sont déterministes. Les temps sont du temps processeur du fil (sauf la sonde d'exécution, en temps réel), sous `bench.lock` ;
la machine restait chargée par ailleurs, et ils varient jusqu'à ×4 d'un passage à l'autre à code égal. Seuls les écarts nettement plus grands, ou
retrouvés à chaque passage, sont retenus. Les optimisations ont été essayées sur des copies ; rien n'a été changé dans `src/`.

## Constats

### GEN-1 — `[BUG]` Un manifeste comparé à lui-même est déclaré en dérive quand un nom se répète dans un tableau à clé

> **Corrigé depuis** : `volumeMounts` s'apparie par `mountPath`, et la n-ième occurrence d'une clé répétée avec la n-ième de l'autre côté. Test : `A_name_repeated_in_a_keyed_list_is_no_difference_and_a_change_of_one_of_them_is_a_single_one`.
- **Où** : `src/Evariops.Kubernetes/Manifests/CrdComparison.cs:403-408` (`KeyOf`), `452-486` (`Keyed`, `Find`)
- **Gravité** : haute     **Chemin** : froid
- **Preuve** : mesuré (sonde). `volumeMounts` est apparié par `name`, or Kubernetes l'apparie par `mountPath` : monter deux fois le même volume avec
  deux `subPath` est courant. `Find` rend toujours le premier élément du nom cherché.
  ```
  ManifestDrift.CompareYaml("pod.yaml", pod, pod)          // le même texte des deux côtés
    spec.containers[c].volumeMounts[cfg].mountPath: "/etc/b" -> "/etc/a"
    spec.containers[c].volumeMounts[cfg].subPath:   "b" -> "a"
  ```
  Même effet pour une variable répétée dans `env` (permis par l'API) : 1 différence d'un document avec lui-même.
- **Coût actuel** : un test de dérive qui échoue sans dérive, et que régénérer ne répare pas. Le Deployment que la bibliothèque génère ne monte qu'un
  volume : il n'est touché que si `Environment` répète un nom. `CompareJson` et `CompareYaml` sont publics et acceptent tout manifeste.
- **Proposition** : apparier `volumeMounts` par `mountPath`, et la *n*-ième occurrence d'une clé à la *n*-ième de l'autre côté. Un index
  `Dictionary<(string Id, int Rang), SimdJsonElement>` donne les deux, et supprime du même coup GEN-8.

### GEN-2 — `[BUG]` `IgnoreDescriptions` ignore aussi un membre qui s'appelle `description`

> **Corrigé depuis** : seule une `description` qui est un texte est ignorée. Test : `A_member_called_description_is_compared_when_the_descriptions_are_not`.
- **Où** : `src/Evariops.Kubernetes/Manifests/CrdComparison.cs:410-415`, utilisé par `Alternatives` (`307`), donc par `Breaking`
- **Gravité** : moyenne     **Chemin** : froid
- **Preuve** : mesuré (sonde). `properties.description` passe de `string` à `integer` : 1 différence par défaut, **0** avec
  `IgnoreDescriptions = true`. Le retrait du membre donne 0 aussi. `Breaking`, un
  `minLength` porté de 1 à 9 dans un `anyOf` : 1 rupture si le membre s'appelle `title2`, **0** s'il s'appelle `description`. Seul le contenu de
  `anyOf`/`oneOf`/`allOf`/`not` est concerné ; le reste de `Breaking` compare le modèle typé.
- **Coût actuel** : une rupture de compatibilité non signalée pour un champ `description`, nom courant.
- **Proposition** : ne sauter que la documentation, qui est une chaîne ; le schéma d'une propriété est un objet.
  ```csharp
  if (options.IgnoreDescriptions && name == "description" && value.ValueKind == SimdJsonValueKind.String) return true;
  ```
  `Skipped` reçoit alors la valeur (`property.Value`), déjà à portée de ses deux appelants (356, 372). Réserve : une valeur `default` qui a un membre
  texte `description` resterait ignorée.

### GEN-3 — Le schéma complet de chaque CRD est recalculé à chaque frappe, puis jeté
- **Où** : `src/Evariops.Kubernetes.SourceGeneration/CustomResourceDefinitionGenerator.cs:34-38`, `Build` (42-109), `VersionBody` (114-199)
- **Gravité** : haute     **Chemin** : chaud (IDE), tiède (compilation)
- **Preuve** : mesuré, raisons des étapes :

  | Édition | `Versions` | Sortie CRD | Textes conservés |
  |---|---|---|---|
  | aucune | `Cached` ×5 | `Cached` | 11/11 |
  | corps de méthode, autre fichier | **`Unchanged` ×5** | `Cached` | 11/11 |
  | commentaire au-dessus d'une classe | `Modified` ×1, `Unchanged` ×4 | `Modified` | 5/11 |
  | une description change | `Modified` ×1, `Unchanged` ×4 | `Modified` | 5/11 |

  `Unchanged` veut dire recalculé puis trouvé égal. Octets par frappe sans rapport avec les CRD :

  | Projet | Octets |
  |---|---|
  | 1 CRD, 70 membres | 2 393 Kio |
  | 5 CRD, 70 membres | 11,6 Mio |
  | 1 CRD dont le `spec` porte un `V1PodTemplateSpec`, références sans XML | 7 499 Kio |
  | le même, références avec leur XML de documentation (GEN-15) | 27 268 Kio |

- **Coût actuel** : minimum par frappe, deux passages. 5 CRD : 43 et 36 ms, contre 28 et 27 ms avec GEN-4 à GEN-6 (médianes 85 et 65, contre 42 et 33) :
  environ **−30 % au minimum, −50 % en médiane**. 1 CRD : 26 et 14 ms, contre 6 et 14 ms : le gain de temps n'est **pas établi**, seul celui des octets l'est.
- **Proposition** : `ForAttributeWithMetadataName` se combine à la `Compilation` ; sa transformation est donc rejouée pour chaque classe attribuée, et
  c'est nécessaire, car un type d'un autre fichier peut changer le schéma. Un cache indexé par les arbres visités serait **faux** (un nouveau type ou un
  `global using` change la liaison sans toucher ces arbres). `RegisterImplementationSourceOutput` n'aide pas : l'hôte de `dotnet format` ne désactive
  aucune sorte de sortie (vérifié par décompilation ; Visual Studio non vérifié). Le levier est le facteur constant : GEN-4, GEN-5 et le `SemanticModel`
  de GEN-6, ensemble, ramènent 2 393 à 1 190 Kio, soit **−50 %**, et 7 499 à 1 992 Kio (**−73 %**) avec le modèle de pod.
- **Garantie** : sortie comparée octet pour octet (`diff -r`), identique sur 3 CRD synthétiques, sur le modèle de pod et sur les CRD de `tests/Evariops.Kubernetes.Tests`,
  `tests/Evariops.Kubernetes.Contract` et `samples/AotOperator`.

### GEN-4 — Chaque description passe par du XML : texte, `XElement`, aplatissement, découpe
- **Où** : `src/Evariops.Kubernetes.SourceGeneration/SchemaBuilder.cs:814-840` (`Describe`)
- **Gravité** : haute     **Chemin** : chaud (IDE)
- **Preuve** : mesuré par neutralisation. Sur 2 393 Kio, `GetDocumentationCommentXml` en coûte environ 119 ; `XElement.Parse`, l'aplatissement et la
  découpe environ 862. C'est le premier poste du générateur.
- **Coût actuel** : environ 980 Kio par frappe et par CRD de 70 membres (41 %).
- **Proposition** : lire `<summary>` dans la syntaxe du commentaire (`DocumentationCommentTriviaSyntax`), et garder le chemin XML pour `<include>`,
  `<inheritdoc>`, un commentaire mal formé et les symboles de métadonnées. Risque : une divergence de blancs entre les deux chemins ; à couvrir par un
  test qui compare les deux sur les mêmes commentaires.

### GEN-15 — Dans l'IDE, le schéma embarque la documentation des types référencés ; à la compilation, non
- **Où** : `src/Evariops.Kubernetes.SourceGeneration/SchemaBuilder.cs:814-840` (`Describe`), appelé pour les membres de types de métadonnées (121)
- **Gravité** : haute     **Chemin** : chaud (IDE)
- **Preuve** : mesuré, un CRD dont le `spec` porte un `V1PodTemplateSpec`. La documentation est fournie par un `DocumentationProvider` qui lit le `.xml`
  voisin de la DLL ; que l'IDE fasse de même est supposé, non vérifié sur Visual Studio.

  | Copie | Octets par frappe, avec XML | Texte émis |
  |---|---|---|
  | actuelle | 27 268 Kio | 339 159 o, 1 205 descriptions |
  | GEN-4 + GEN-5 | 21 755 Kio | identique |
  | + ne pas décrire les types référencés | **1 993 Kio (−93 %)** | 55 648 o, celui obtenu sans XML |

  Le vrai `csc` (`dotnet build`, `.xml` présent à côté de la DLL) n'émet que les descriptions des types du projet : un `V1Container` embarqué n'en a aucune.
- **Coût actuel** : 27 Mio par frappe pour des descriptions que le CRD livré n'a pas. L'IDE montre un autre CRD que celui de la DLL.
- **Proposition** : en tête de `Describe`, après `[Description]` :
  ```csharp
  if (symbol.DeclaringSyntaxReferences.Length == 0) return null;   // csc n'a pas la documentation des références
  ```
  Le CRD livré ne change pas (sortie égale à celle sans XML, `diff -r`). Si ces descriptions sont voulues, c'est l'inverse qu'il faut corriger, au prix d'un
  CRD de 339 Ko. Reste un écart possible pour une référence de projet, que l'IDE voit en source et `csc` en DLL (lecture).

### GEN-5 — Chaque attribut cherché reconstruit le nom complet de tous les attributs du symbole
- **Où** : `SchemaBuilder.cs:896-908` (`Attribute`, `Has`), `204`, `261`, `328`, `576`, `792` ; `CustomResourceDefinitionGenerator.cs:424-425`
- **Gravité** : moyenne     **Chemin** : chaud (IDE)
- **Preuve** : mesuré : 2 393 → 2 110 Kio (−283 Kio, −12 %) en comparant sans chaîne. Une propriété subit une dizaine de recherches, et chacune appelle
  `ToDisplayString()` sur chaque attribut.
- **Proposition** : comparer `Name`, puis remonter `ContainingNamespace` segment par segment ; le nom simple écarte presque tout.
  ```csharp
  static bool Is(INamedTypeSymbol type, string fullName)
      => fullName.EndsWith(type.Name, StringComparison.Ordinal) && fullName.Length > type.Name.Length
         && fullName[fullName.Length - type.Name.Length - 1] == '.'
         && InNamespace(type, fullName, fullName.Length - type.Name.Length - 1);
  ```
  Ensuite, lire les attributs d'une propriété **une seule fois** dans une petite structure de faits plutôt que dix fois (non mesuré).

### GEN-6 — Travail refait ou fait pour rien dans `SchemaBuilder`
- **Où** : `SchemaBuilder.cs:541`, `742-744`, `767-782`, `80/126/159`, `154/395` ; `CustomResourceDefinitionGenerator.cs:144`
- **Gravité** : basse     **Chemin** : chaud (IDE)
- **Preuve** : 541 mesuré ; le reste, lecture.
  - `DefaultValue` (541) demande un `SemanticModel` neuf par valeur par défaut : environ 55 Kio. Garder le dernier, par arbre.
  - `ImmutabilityRule` (742-744) construit `CelField(name)` pour **toute** propriété, avant de savoir si elle est `[Immutable]` ; `CelField` fait un
    `ToString()` par caractère. Tester l'attribut d'abord.
  - `IsRequired` est évalué jusqu'à trois fois par propriété et `IgnoreCondition` deux fois.
  - `VersionBody` (144) crée un `SchemaBuilder` après chaque partie ; le dernier ne sert jamais.
  - Un type rencontré plusieurs fois est redéveloppé à chaque fois, jusqu'à `MaxDepth` 12. Une mémoïsation par `(type, annotations du membre)` est
    possible, mais la clé doit porter tout ce qui influe sur le schéma : gain non mesuré.

### GEN-7 — Une ligne insérée au-dessus d'une classe réémet tous les CRD de l'assembly
- **Où** : `Diagnostics.cs:129` (`LocationInfo`) ; `CustomResourceDefinitionGenerator.cs:46`, `108`, `289` (localisation dans le modèle) ; `39`, `274-303` (`Collect`)
- **Gravité** : moyenne     **Chemin** : chaud (IDE)
- **Preuve** : mesuré, tableau de GEN-3 : `Versions` `Modified` et 6 textes sur 11 reconstruits, alors que le texte produit est le même. Octets :
  12,4 Mio au lieu de 11,6.
- **Coût actuel** : environ 0,8 Mio de textes neufs par frappe, plus la réanalyse par Roslyn des fichiers émis (non chiffrée). Deux causes : le modèle
  porte une position qui ne sert qu'à `EVKUBE106`, et une seule sortie couvre tout l'assembly.
- **Proposition** : une sortie par CRD, le registre à part, les diagnostics et les positions dans leur propre branche.
  ```csharp
  var schemas = versions.Select(static (v, _) => v.WithoutLocations());
  var crds = schemas.Collect().SelectMany(static (all, _) => GroupByCrd(all));    // groupes à égalité de valeur
  context.RegisterSourceOutput(crds, static (o, crd) => EmitCrd(o, crd));
  context.RegisterSourceOutput(crds.Select(static (c, _) => c.Owner).Collect(), static (o, names) => EmitRegistry(o, names));
  context.RegisterSourceOutput(versions.Collect(), static (o, all) => Report(o, all));
  ```
  À préserver : l'ordre ordinal du registre et la validation entre versions (`EVKUBE106`).
- **Tests** : `GeneratorTests.cs` (~170-183) et `CrdGeneratorTests.cs` (~528-540) acceptent `Unchanged`. Ils ne voient donc ni le recalcul (GEN-3) ni
  ce défaut ; ajouter l'édition au-dessus de la classe et la raison des étapes de sortie.

### GEN-8 — L'appariement des tableaux à clé est quadratique, avec deux allocations par comparaison
- **Où** : `CrdComparison.cs:452-489`, `529-536`
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : mesuré, document comparé à lui-même. Chaque `KeyText` crée un `ArrayBufferWriter<byte>(64)` et une chaîne, des deux côtés, pour chaque paire.

  | Éléments (`env`) | 50 | 200 | 800 | 3 200 |
  |---|---|---|---|---|
  | Octets | 1,6 Mo | 22,8 Mo | 356 Mo | 5,7 Go |

- **Coût actuel** : négligeable aux tailles usuelles (0,5 ms pour 50) ; 2,3 s pour 3 200 éléments.
- **Proposition** : l'index de GEN-1.

### GEN-9 — Comparer deux documents égaux coûte autant que chercher leurs différences
- **Où** : `CrdComparison.cs:349-401` (`Diff`), `355`, `371`, `538` (`Child`)
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : mesuré : 806 464 o pour un CRD de 11 Ko comparé à lui-même, 10,6 Mo pour 149 Ko. Un chemin (`path + "." + name`) est construit pour chaque
  nœud, deux fois par objet, même sans différence.
- **Proposition** : sortir d'emblée si `expected.SequenceEqual(actual)`, cas nominal d'un test de dérive (après GEN-1, pour ne pas masquer le défaut),
  puis ne matérialiser le chemin qu'à la première différence. Risque : le raccourci ne signalerait plus un JSON invalide présent des deux côtés.

### GEN-10 — `VerdictSwitchAnalyzer` parcourt tout l'assembly pour le premier `switch`, même sur un `int`
- **Où** : `src/Evariops.Kubernetes.SourceGeneration/Operators/VerdictSwitchAnalyzer.cs:38-40`, `219-247`
- **Gravité** : moyenne     **Chemin** : chaud (IDE), tiède (compilation)
- **Preuve** : mesuré sur `tests/Evariops.Kubernetes.Tests` (80 types source), rappels de l'analyseur appelés hors du pilote de Roslyn, compilation neuve :
  1 668 Kio au premier `switch`, qu'il porte sur un `int` ou sur une énumération. Avec le test du type d'abord : **0 Kio** sur un `int`, inchangé sur
  une énumération. Temps du premier `switch` sur un `int` : 38 ms → 10 µs.
- **Coût actuel** : une fois par compilation, donc par frappe dans l'IDE si le document a un `switch` (lecture). Une partie est de la liaison de symboles qu'une
  compilation complète ferait de toute façon ; dans l'IDE, elle est à la charge de l'analyseur.
- **Proposition** : `governed` ne contient que des énumérations et des classes abstraites (`Add`, 249-255). Le vérifier avant d'évaluer le `Lazy` :
  ```csharp
  private static bool CanBeGoverned(ITypeSymbol? type) => type is INamedTypeSymbol { SpecialType: SpecialType.None } named
      && (named.TypeKind == TypeKind.Enum || named.TypeKind == TypeKind.Class && named.IsAbstract);
  ```

### GEN-11 — `WallClockAnalyzer` construit un nom complet pour chaque appel statique et chaque `new`
- **Où** : `src/Evariops.Kubernetes.SourceGeneration/Operators/WallClockAnalyzer.cs:39`, `46`, `53`
- **Gravité** : basse     **Chemin** : chaud (IDE), tiède (compilation)
- **Preuve** : mesuré, même projet, 9 439 rappels : 1 125 → 741 Kio, et 741 Kio est le plancher de l'hôte de mesure (80 o par rappel, comme pour les
  analyseurs qui n'allouent rien). L'analyseur alloue donc 385 Kio, ramenés à **0**. **Le gain de temps
  n'est pas établi** : 5 ms avant et 12 ms après sous verrou, dans un passage où des analyseurs non modifiés variaient de ×1,5 à ×4,4.
- **Proposition** : filtrer sur `property.Name`, `method.Name` ou `ContainingType.Name` dans le motif, avant `ToDisplayString()` ; une dizaine de noms
  suffisent. Mieux : résoudre les huit types au `CompilationStart` et comparer les symboles.

### GEN-12 — Le CRD fait l'aller-retour JSON → modèle → JSON à chaque démarrage
- **Où** : `CustomResourceDefinitionGenerator.cs:368-395` (code émis) ; `src/Evariops.Kubernetes/Operators/CrdInstaller.cs:45`, `157-164` ; `samples/AotOperator/Program.cs:27`
- **Gravité** : basse     **Chemin** : froid (démarrage)
- **Preuve** : mesuré. Le JSON est déjà émis en `u8` statique. `CustomResourceDefinitions.All()` le désérialise au démarrage de chaque réplica,
  `CrdInstaller` garde le graphe pour la vie du processus, puis l'application le resérialise.

  | CRD | JSON | Désérialiser | Resérialiser |
  |---|---|---|---|
  | 70 membres | 11 Ko | 78 736 o | 39 872 o |
  | 265 membres | 39 Ko | 283 064 o | 165 728 o |

- **Coût actuel** : 119 Ko et environ 70 µs, une fois par CRD de 70 membres. Faible ; le graphe retenu est le vrai résidu (taille non mesurée).
- **Proposition** : une surcharge d'`InstallCrds` qui prend le nom et les octets UTF-8, envoyés tels quels. L'hébergement ne lit que les noms, le groupe
  et le pluriel. À préserver : la forme typée, pour qui modifie le CRD avant de l'appliquer.

### GEN-13 — Les verbes `generate` et `drain` sont dans chaque binaire AOT
- **Où** : `src/Evariops.Kubernetes.Hosting/OperatorEndpoints.cs:180-207` ; `src/Evariops.Kubernetes/Manifests/OperatorManifests.cs:286`
- **Gravité** : basse     **Chemin** : froid
- **Preuve** : mesuré, `samples/AotOperator` publié en net11.0 linux-x64 : 18 210 688 o avec `RunOperatorAsync` et `.Manifests(…)`, 17 310 848 o avec
  `RunAsync` seul, soit **−899 840 o (−4,9 %)**. L'écart couvre les deux verbes, pas `OperatorManifests` seul.
- **Coût actuel** : 0,9 Mo d'image pour un outil de compilation. Les options passées à `Generate` sont aussi construites à chaque démarrage sans `generate`.
- **Proposition** : c'est un choix de conception (un seul binaire, un `generate` toujours en phase avec le code). Un `[FeatureSwitchDefinition]` permettrait
  à l'élagueur de retirer `generate` sur demande ; une surcharge `Generate(args, Func<OperatorManifestOptions>)` éviterait la construction.

### GEN-14 — Petits coûts et cas limites
- **Où** : ci-dessous     **Gravité** : basse     **Chemin** : froid sauf mention     **Preuve** : lecture sauf mention
  - `CancellationAnalyzer.cs:43` : `AnalyzeControlFlow` avant le test, moins cher, du type attrapé (47-58). Quatre `catch` seulement dans le projet
    mesuré : aucun gain visible (7,9 Kio avant et après).
  - `KubernetesResourceGenerator.cs:28-31`, `48-49` : quatre `Regex` interprétées, position et nom complet calculés même sans diagnostic. Chaud (IDE), petit.
  - `CustomResourceDefinitionGenerator.cs:368-420` : `AppendLine` écrit des CRLF sous Windows, l'autre générateur des `\n` : le texte émis dépend du système.
  - `CustomResourceDefinitionGenerator.cs:197-198` : le JSON est recopié (`Substring`) avant l'assemblage.
  - `ManifestDrift.cs:100` : deux documents de mêmes type, espace et nom dans un fichier s'écrasent. **Mesuré** : une différence sur le premier donne 0
    différence. L'`apiVersion` manque à la clé. Signaler le doublon.
  - `CrdComparison.cs:517-524` : les nombres sont comparés en `double`. **Mesuré** : 9007199254740993 et 9007199254740992 sont jugés égaux.
  - `CrdComparison.cs:315-325`, `424-450` ; `Rbac.cs:331-380` : `List.Contains` en boucle, quadratique, sur de petits nombres.
  - `Rbac.cs:399-400` : sous-chaînes dans `MatchesResource` ; des `ReadOnlySpan<char>` suffisent.
  - `YamlWriter.cs` : une chaîne par scalaire et des énumérateurs doublés ; mesuré : 271 592 o pour un CRD de 70 membres (19 Ko de YAML).
  - `OperatorManifests.cs:314-329` : `Crds()` ajoute l'annotation `keep` aux CRD **de l'appelant**. `544-552`, `719-756`, `784-797` : `Replace` en chaîne,
    `ToString()` par caractère.

## Challengé et conservé

- `ForAttributeWithMetadataName` plutôt que `CreateSyntaxProvider` : l'index des attributs écarte les fichiers sans rapport.
- Modèles `record` + `EquatableArray`, sans symbole, nœud ni `Compilation` : c'est ce qui rend la sortie `Cached` (mesuré).
- `KubernetesResourceGenerator` : pas de position dans un modèle valide ; sa sortie reste `Cached` dans tous les scénarios (mesuré).
- `[assembly: GenerateCustomResourceDefinitions]` sur demande : sans lui, aucun schéma n'est construit (lecture).
- `CustomResourceDefinitionJson` en `ReadOnlySpan<byte>` `u8` : données de l'image, zéro allocation.
- JSON répété dans la classe de chaque version : le compilateur le déduplique (mesuré : trois versions, une seule copie dans la DLL).
- `EnableConcurrentExecution`, `ConfigureGeneratedCodeAnalysis(None)` et sortie immédiate quand les types de la bibliothèque manquent : partout.
- `WriteOwnership`, `PatchConstruction`, `FinalizerIdentifier`, `LeaderHeartbeat`, `ControllerState`, `CustomResource` : au plancher de l'hôte (80 à 95 o par
  rappel) ; le nom ou le type filtre d'abord.
- `OperatorSymbols.Of` construit par six analyseurs : environ 10 Kio par analyseur et par compilation ; le partager compliquerait pour peu.
- `JsonObject.Set` en recherche linéaire : l'ordre d'insertion est voulu, et les objets sont petits.
- `YamlWriter` et `OperatorManifests` en `StringBuilder` : lisibles, exécutés à la génération seulement.
- `netstandard2.0` et Roslyn 5.0.0 épinglés : exigés pour se charger dans tous les hôtes visés.

## Couverture

| Fichier | Lignes | Lu | Constats |
|---|---|---|---|
| `Manifests/CrdComparison.cs` | 548 | oui | GEN-1, 2, 8, 9, 14 |
| `Manifests/ManifestDrift.cs` | 110 | oui | GEN-1, 14 |
| `Manifests/OperatorManifests.cs` | 798 | oui | GEN-13, 14 |
| `Manifests/Rbac.cs` | 407 | oui | GEN-14 |
| `Manifests/SchemaAttributes.cs` | 215 | oui | aucun |
| `Manifests/YamlWriter.cs` | 393 | oui | GEN-14 |
| `SourceGeneration/CustomResourceDefinitionGenerator.cs` | 465 | oui | GEN-3, 5, 6, 7, 12, 14 |
| `SourceGeneration/SchemaBuilder.cs` | 963 | oui | GEN-4, 5, 6, 15 |
| `SourceGeneration/Json.cs` | 154 | oui | conservé |
| `SourceGeneration/Diagnostics.cs` | 129 | oui | GEN-7 |
| `SourceGeneration/EquatableArray.cs` | 61 | oui | conservé |
| `SourceGeneration/Polyfills.cs` | 7 | oui | aucun |
| `SourceGeneration/Evariops.Kubernetes.SourceGeneration.csproj` | 29 | oui | conservé |
| `SourceGeneration/packages.lock.json` | 119 | oui | aucun |
| `SourceGeneration/AnalyzerReleases.Shipped.md` | 3 | oui | aucun |
| `SourceGeneration/AnalyzerReleases.Unshipped.md` | 24 | oui | aucun |
| `SourceGeneration/Operators/OperatorSymbols.cs` | 98 | oui | conservé |
| `SourceGeneration/Operators/VerdictSwitchAnalyzer.cs` | 257 | oui | GEN-10 |
| `SourceGeneration/Operators/WallClockAnalyzer.cs` | 80 | oui | GEN-11 |
| `SourceGeneration/Operators/LeaderHeartbeatAnalyzer.cs` | 84 | oui | conservé |
| `SourceGeneration/Operators/DecideAnalyzer.cs` | 155 | oui | aucun (aucun rappel sur le projet mesuré : coût non mesuré) |
| `SourceGeneration/Operators/FinalizerIdentifierAnalyzer.cs` | 155 | oui | conservé |
| `SourceGeneration/Operators/OperatorDiagnostics.cs` | 48 | oui | aucun |
| `SourceGeneration/Operators/ControllerStateAnalyzer.cs` | 124 | oui | conservé |
| `Client.SourceGeneration/KubernetesResourceGenerator.cs` | 235 | oui | GEN-14 |
| `Client.SourceGeneration/Model.cs` | 32 | oui | conservé |
| `Client.SourceGeneration/CustomResourceAnalyzer.cs` | 65 | oui | conservé |
| `Client.SourceGeneration/CancellationAnalyzer.cs` | 173 | oui | GEN-14 |
| `Client.SourceGeneration/WriteOwnershipAnalyzer.cs` | 158 | oui | conservé |
| `Client.SourceGeneration/PatchConstructionAnalyzer.cs` | 75 | oui | conservé |
| `Client.SourceGeneration/Diagnostics.cs` | 95 | oui | aucun |
| `Client.SourceGeneration/EquatableArray.cs` | 61 | oui | conservé |
| `Client.SourceGeneration/Polyfills.cs` | 7 | oui | aucun |
| `Client.SourceGeneration/Evariops.Kubernetes.Client.SourceGeneration.csproj` | 29 | oui | conservé |
| `Client.SourceGeneration/packages.lock.json` | 119 | oui | aucun |
| `Client.SourceGeneration/AnalyzerReleases.Shipped.md` | 3 | oui | aucun |
| `Client.SourceGeneration/AnalyzerReleases.Unshipped.md` | 18 | oui | aucun |
