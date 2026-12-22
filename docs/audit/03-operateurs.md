# Lot 03 — Moteur opérateur

> *En cours de rédaction : constats écrits au fil de la lecture.*

## Constats

### OPE-1 — [BUG] Un délai de plus de 15 min 22 s fait déborder le calcul d'armement du timer : la file tourne à vide et brûle un à deux cœurs
- **Où** : `src/Evariops.Kubernetes/Operators/WorkQueue.cs:454` (`Arm`)
- **Gravité** : haute     **Chemin** : chaud (le timer se réarme en boucle, sous le verrou de la file)
- **Preuve** : mesuré, sur `TimeProvider.System`, Linux.
- **Coût actuel** : `wait * TimeSpan.TicksPerSecond / _time.TimestampFrequency` multiplie avant de diviser. Sous Linux et macOS la
  fréquence est 10⁹ : `wait` est en nanosecondes, et `wait × 10⁷` dépasse `long.MaxValue` dès 922 s. Négatif, le produit tombe dans
  `Math.Max(1, …)` : le timer est armé à 100 ns, `Fire` ne trouve rien d'échu, réarme à 100 ns, et ainsi de suite.

  | Échéance la plus proche de la file | 1ᵉʳ armement | Armements en 1 s | CPU en 1 s |
  |---|---|--:|--:|
  | 5 min | 4 min 59,99 s | 1 | 5 ms |
  | 15 min | 14 min 59,99 s | 1 | 0 ms |
  | 16 min | 100 ns | 17 409 | 1 008 ms |
  | 30 min | 100 ns | 14 184 | 994 ms |
  | 40 min | 9 min 15 s (replié en positif, sans dommage) | 1 | 0 ms |
  | 1 h | 100 ns | 39 008 | 1 891 ms |
  | 24 h | 100 ns | 38 655 | 1 749 ms |

  Il suffit que l'échéance **la plus proche** soit au-delà : `Resync` à 30 min, 1 h ou 10 h (le défaut de controller-runtime), ou un
  `RequeueAfter` long (rotation de certificat) dans une file au repos. Avec les défauts (`Resync` 5 min ±20 %) rien ne se voit. Les tests
  ne peuvent pas l'attraper : `ManualTimeProvider` a une fréquence de 10⁷ (`ManualTimeProvider.cs:54`), Windows aussi.
- **Proposition** : laisser le `TimeProvider` convertir, sans produit intermédiaire (voir OPE-2 pour l'arrondi) :
  ```csharp
  long now = _time.GetTimestamp();
  TimeSpan wait = due <= now ? TimeSpan.Zero : _time.GetElapsedTime(now, due);
  ```
  Test à ajouter : une horloge manuelle de fréquence 10⁹. Aucune garantie touchée.

