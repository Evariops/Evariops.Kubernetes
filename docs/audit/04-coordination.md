# Lot 04 — Coordination et périphérie

> En cours : sources lues en entier, constats en cours de vérification.

## Constats

### COO-1 — Chaque scrutation d'un volume monté relit tous ses fichiers avant de regarder si la version a changé
- **Où** : `src/Evariops.Kubernetes/Pods/MountedSecret.cs:275` (`Reload` lit tout), `:282` (compare la version ensuite) ; la version est pourtant connue dès `:93`
- **Gravité** : moyenne     **Chemin** : tiède (toutes les 10 s par volume, et à chaque événement du `FileSystemWatcher`)
- **Preuve** : mesuré (sonde, 3 fichiers `tls.crt`/`tls.key`/`ca.crt`, contenu inchangé)
- **Coût actuel** : 27 µs et 4 296 B par scrutation en disposition kubelet, sous `_gate`, alors que lire la seule cible de `..data` coûte
  1,5 µs et 424 B. Pour un dossier ordinaire : 32 µs, 4 024 B et un SHA-256 du contenu. La clé privée est recopiée sur le tas à chaque
  scrutation, 8 640 fois par jour, sans effacement : c'est aussi un défaut d'hygiène.
- **Proposition** : comparer la cible du lien avant de lire, dans `Reload` :
  ```csharp
  if (MountedSecret.TargetVersion(Directory) is { } target && (target == _version || target == _refused))
  {
      return target == _version;
  }
  ```
  avec `TargetVersion` = `Path.GetFileName(DataTarget(directory)?.TrimEnd('/'))`. Le kubelet ne modifie jamais un dossier horodaté en
  place, donc une cible égale vaut un contenu égal. Gain : ×17 en temps, ×10 en octets. Garantie préservée : la scrutation reste la
  garantie, le watcher le raccourci. Pour un dossier ordinaire, garder la lecture (la date de modification ne prouve rien).

