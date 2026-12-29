# OctetLedger v0.14.0 — Architecture stockage v7, API de requêtes et fiabilité réseau

> Statut : **M1 implémentée localement** (non publiée ; en attente de la qualification multiplateforme M2 et de l'autorisation de publication M3).

## 1. Résumé des choix d'architecture

### Stockage SQLite — Schéma v7 (`application_id = OLDG`, `user_version = 7`)

Le diagnostic du schéma v6 a montré que chaque intervalle mesuré écrivait une ligne complète (~240–260 o avec B-tree de table + autoindex PK + index temporel), répétant un GUID texte de ~38 o et un horodatage ISO-8601 texte de 33 o pour chaque interface et chaque minute, y compris lorsque le trafic était nul (~60 % des lignes dans le profil d'endurance rapporté par Octelyo).

Architecture retenue :
1. **`adapter_state`** conserve `interface_id TEXT PRIMARY KEY` et ajoute `adapter_key INTEGER NOT NULL UNIQUE` (clé entière compacte attribuée de manière déterministe).
2. **`traffic_minute`** (`WITHOUT ROWID`) ne stocke que les intervalles positifs (`bytes_received > 0 OR bytes_sent > 0`), indexés par `(adapter_key, minute_epoch)` (epoch Unix entier en secondes) + index `ix_traffic_minute_time(minute_epoch)`.
3. **`traffic_zero_span`** (`WITHOUT ROWID`) compresse par plages (RLE) les intervalles consécutifs **réellement mesurés à zéro** par interface, bornés à **1 heure UTC** (`55 s <= durée <= 90 s`, `longest_interval_seconds <= 90 s`). Les intervalles isolés ou après interruption (`> 90 s`) restent non fusionnés afin de préserver leur durée exacte et la distinction avec une absence de mesure.
4. **`traffic_archive_day`** (`WITHOUT ROWID`) passe à `(adapter_key, day_epoch)` avec index `ix_traffic_archive_day_time(day_epoch)`.
5. **`collection_sample`** remplace `captured_utc` texte par `captured_epoch_ms INTEGER NOT NULL` + index `ix_collection_sample_time(captured_epoch_ms)`.
6. **`collection_state`**, **`collection_gap`**, **`collection_archive_day`** et **`application_traffic_hour`** sont conservés inchangés.

### Options étudiées et écartées

- **Stockage clairsemé pur (suppression des zéros sans couverture)** : écarté — impossible de distinguer un trafic réellement mesuré à 0 d'une période non mesurée, déconnectée ou interrompue.
- **Compression RLE multi-jours sans borne horaire** : écarté — complique les agrégations horaires/journalières locales et les frontières DST/rétention sans gain significatif face au bornage par heure UTC (~0,4 Mio pour 6 interfaces inactives sur 90 jours).
- **Changement forcé de `journal_mode` vers `WAL` par défaut** : écarté — risque de régression sur la sauvegarde/restauration simple fichier et les lecteurs externes existants ; `DELETE` reste le mode par défaut, et `RunMaintenance` exécute `wal_checkpoint(PASSIVE)` uniquement si une base est déjà en mode `WAL`.
- **`VACUUM` automatique après rétention ou migration** : écarté — opération bloquante et coûteuse en écritures disque ; SQLite réutilise automatiquement les pages libérées. `octetledger db vacuum` reste disponible à la demande.
- **Déduplication fondée sur l'adresse MAC** : écarté — peut fusionner à tort des interfaces légitimes ou distinctes.

## 2. Sémantique impérative des mesures

| État | Représentation v7 |
|---|---|
| Trafic mesuré positif | Ligne dans `traffic_minute` (`bytes_received > 0 OR bytes_sent > 0`) |
| Trafic mesuré nul | Plage explicite dans `traffic_zero_span` (`interval_count`, `total_interval_seconds`, `longest_interval_seconds`) + comptage dans `collection_sample` |
| Interface déconnectée | `collection_gap` (`reason = 'interface_not_up'`) + `last_observed_active = 0` |
| Interface disparue/exclue | `collection_gap` (`interface_not_observed` / `interface_excluded`) |
| Interruption / veille | `collection_gap` (`unknown_collection_gap`) ; plage zéro > 90 s jamais fusionnée |
| Changement d'identité/type | `collection_gap` (`interface_identity_changed`) + ré-initialisation de la référence |
| Compteur négatif/invalide | `collection_gap` (`counter_unavailable`) + ré-initialisation |
| Période antérieure / non suivie | `collection_gap` synthétisé (`unknown_coverage`) |

Aucune absence de ligne n'est jamais interprétée comme un trafic nul.

## 3. Migration et compatibilité descendante

La migration depuis les schémas officiellement supportés (`v1` à `v6`) vers `v7` est déclenchée à l'ouverture de `TrafficStore` :

1. Vérification préalable de `user_version` et `application_id` (`OLDG`). Une base `> 7` est immédiatement refusée sans aucune modification (y compris sans toucher au mode journal).
2. Vérification de l'espace disque libre disponible (`max(2 × (taille_db + taille_wal), 1 Mio)`).
3. Sauvegarde cohérente préalable via `SqliteConnection.BackupDatabase` (compatible WAL) vers `<db>.pre-v<X>-to-v7.bak`, vérifiée par `TrafficDatabaseSchema.Validate` avant remplacement atomique du fichier temporaire.
4. Migration intégrale dans une seule transaction `IMMEDIATE` (`foreign_keys = OFF` le temps de la reconstruction de `adapter_state`, réactivé et contrôlé par `PRAGMA foreign_key_check` après commit).
5. Vérification **avant/après** dans la même transaction des totaux `SUM(bytes_received)`, `SUM(bytes_sent)`, du nombre total d'intervalles (`COUNT(*) + SUM(interval_count)`), de la somme de `interval_seconds`, du maximum de `longest_interval_seconds` et des archives. Tout écart déclenche un rollback complet.
6. Aucune information absente des anciennes bases n'est fabriquée rétroactivement.

**Retour arrière** : `OctetLedger` v0.13.0 refuse d'ouvrir ou d'écrire dans une base v7 (`user_version = 7 > 6`). Pour revenir à v0.13.0 après migration, il faut restaurer le fichier `.pre-v6-to-v7.bak` (les mesures collectées après la migration ne sont pas rétro-converties).

## 4. Fiabilité du moteur réseau

- **Linux / SR-IOV (`IFLA_MASTER` + `IFF_SLAVE`)** :
  - `LinuxNetlinkParser` expose désormais `IsSlave` (`IFF_SLAVE = 0x0800`).
  - `ReadViaProcNetDev` résout désormais le lien symbolique `/sys/class/net/<if>/master`.
  - `NetworkInterfaceClassifier.ApplyBoundaryPolicy` exclut des totaux physiques par défaut une interface esclave dont le `MasterInterfaceName` correspond à une interface physique comptée (cas Azure/Hyper-V `enP* -> eth0` observé en CI v0.13.0), tout en préservant les interfaces physiques rattachées à un bridge (`br0`, `docker0`) ou un bond (`bond0`). Les mesures individuelles restent accessibles par sélection explicite.
  - `NetworkInterfaceSelector.SelectPrimary(IEnumerable<NetworkInterfaceSample>, ...)` applique cette même politique.
- **macOS (`getifaddrs` + `sysctl IFMIB_IFDATA`)** :
  - Vérification de `sdl_len >= 6` avant lecture de `sdl_index` / `sdl_type`.
  - `scripts/probes/macos_ifmib_check.c` vérifie explicitement les tailles/offsets attendus et retourne un code non nul en cas d'écart ABI.
  - Validation unitaire > 4 Gio (test simulé > 1 Tio) sans troncature ; la validation native > 4 Gio en trafic réel reste à exécuter pendant la M2.
- **Multi-VPN** : ajout d'une limitation explicite lorsque plusieurs interfaces VPN/tunnel sont simultanément actives pour signaler le risque de chevauchement (VPN imbriqués / split tunnel).
- **Continuité de collecte** : détection des changements de type sous un même identifiant (`Ethernet <-> Tunnel/Loopback`) et des compteurs négatifs dans `TrafficStore.CollectFrame`.
- **Restauration SQLite POSIX** : en plus du verrou exclusif `flock` (`FileShare.None`) et de la récupération WAL contrôlée, une sonde SQLite non mutante (`BEGIN EXCLUSIVE; ROLLBACK;`) détecte les transactions SQLite actives (lecture ou écriture) sur les fichiers ayant un en-tête SQLite valide. **Limite réelle OS** : sur POSIX, `rename()` ne peut pas détecter ni bloquer un processus externe tiers maintenant un descripteur SQLite *inactif* sans transaction en cours.

## 5. Résultats de benchmarks M1 (Windows x64, .NET 10.0.16, données synthétiques déterministes)

| Scénario | Taille v0.13.0 | Taille v0.14.0 | Gain taille | `total-report` v0.13.0 | `total-report` v0.14.0 |
|---|---:|---:|---:|---:|---:|
| `octelyo-profile-4d-10if` (4 actives, 6 inactives, 4 j) | 14,27 Mio | **1,65 Mio** | -88,4 % | 458,9 ms | **49,4 ms** |
| `all-idle-7d-10if` (0 active, 10 inactives, 7 j) | 24,75 Mio | **0,52 Mio** | -97,9 % | 730,0 ms | **4,3 ms** |
| `active-30d-1if` (100 % active, 1 if, 30 j) | 14,32 Mio | **4,00 Mio** | -72,1 % | 117,4 ms | **38,8 ms** |
| `mixed-vpn-30d-5if` (intermittent + VPN, 30 j) | 50,10 Mio | **3,62 Mio** | -92,8 % | 734,2 ms | **43,0 ms** |
| `octelyo-90d-10if-raw` (4 actives, 6 inactives, 90 j) | 321,59 Mio | **35,31 Mio** | -89,0 % | 5 816,5 ms | **409,0 ms** |
| `mixed-30d-20if` (5 actives, 15 inactives, 30 j) | 209,07 Mio | **15,16 Mio** | -92,7 % | 14 415,0 ms | **246,7 ms** |
| `retained-1y-10if` (90 j bruts + 275 j archivés) | 322,16 Mio | **35,50 Mio** | -89,0 % | 7 565,0 ms | **390,8 ms** |
| `retained-5y-10if` (90 j bruts + 1 735 j archivés) | 325,11 Mio | **36,48 Mio** | -88,8 % | 15 082,5 ms | **476,0 ms** |

Exactitude vérifiée (`exact = True`) sur 100 % des scénarios. Migration synthétique v6 → v7 (57 600 lignes, 4 j, 10 interfaces) : **2,26 s**, sauvegarde temporaire 14,27 Mio, taille après migration sans `VACUUM` 15,55 Mio (dont ~13,9 Mio de pages libres réutilisables immédiatement par SQLite), totaux exacts.

Nouvelles API de consultation sur la base 5 ans (36,48 Mio) :
- `GetHistoryBounds()` : **2,56 ms** (1,7 Kio alloués)
- `GetCollectionStatus()` : **0,71 ms** (2,1 Kio alloués)
- `ReadBucketsRange` (1 interface, 1 jour, sans zéros) : **6,39 ms** (226,5 Kio alloués vs 4 761 Kio en v0.13.0)

## 6. Travaux restant à qualifier en M2

- Exécution native complète sur les 6 architectures CI (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`) avec le SDK `10.0.405` de `global.json` (incluant `dotnet format --verify-no-changes`).
- Validation native SR-IOV sur VM Linux cloud (`enP*` + `eth0`, capture `ip -s link` et `octetledger interfaces`).
- Validation native macOS `macos_ifmib_check.c` (code retour 0) et observation réelle de compteurs > 4 Gio si disponible.
- Validation native POSIX des verrous `Restore` sous Linux et macOS.
- Matrice complète de benchmarks (`--mode full`) et tests de cycle de vie Windows/Unix.
- Audit d'optimisation éventuel de `ReadBucketsPage` (poussée de `LIMIT` dans chaque branche du `UNION ALL` pour passer sous 5 ms sur les bases 90 j / 5 ans).
