# Guide d'intégration Octelyo — `OctetLedger.Core` v0.14.0

Ce document finalise le guide destiné au futur assistant d'intégration d'**Octelyo** (GPL-3.0). Aucune modification n'a été apportée au dépôt Octelyo.

## 1. Intégration du paquet `OctetLedger.Core` v0.14.0

- **Licence** : MIT (compatible GPL-3.0 en conservant `LICENSE` et la notice de copyright).
- **Paquet qualifié M2** (commit `0c85472`, CI `52512997092`, 6/6 plateformes vertes) :
  - Fichier : `OctetLedger.Core.0.14.0.nupkg` (`133 547` octets)
  - SHA-256 : `68b2203ce6615766f8b68683675ad6321f7517402d65cdbb264eeae997e3607b`
  - Dépendance unique : `Microsoft.Data.Sqlite` `10.0.16`
- **Modes d'intégration** :
  1. Paquet NuGet local (testé avec un projet `.NET 10` externe isolé : `EXTERNAL_NUGET_CONSUMER=OK`).
  2. Sous-module Git verrouillé sur le tag `v0.14.0` (après publication M3).

## 2. Migration d'une base Octelyo existante (schéma v6 → v7)

- La migration est **automatique et transactionnelle** dès le premier `new TrafficStore(dbPath)`.
- Avant toute modification, le moteur :
  1. Refuse une base `user_version > 7` ou `application_id != OLDG` sans rien modifier.
  2. Vérifie l'intégrité référentielle (aucune référence orpheline) et l'espace disque libre (`max(2 × (db + wal), 1 Mio)`).
  3. Crée une sauvegarde cohérente compatible WAL : `<db>.pre-v6-to-v7.bak`, vérifiée par `TrafficDatabaseSchema.Validate`.
  4. Exécute la conversion dans une transaction `IMMEDIATE` unique et vérifie les totaux RX/TX, le nombre d'intervalles, la somme de `interval_seconds` et le maximum de `longest_interval_seconds` avant/après.
  5. Gère la concurrence d'ouverture simultanée (réutilisation propre d'une sauvegarde valide existante et vérification de version sous verrou d'écriture).
- **Précaution — anciennes versions d'Octelyo** : un binaire embarquant `OctetLedger.Core` v0.13.0 **refuse** d'ouvrir une base v7 (`user_version = 7 > 6`). Pour revenir à v0.13.0, il faut restaurer le fichier `.pre-v6-to-v7.bak` (les données collectées après migration ne sont pas rétro-converties).
- **Compaction facultative après migration** : aucun `VACUUM` automatique n'est déclenché. Les anciennes pages sont marquées libres et réutilisées automatiquement par SQLite. Pour récupérer l'espace immédiatement (collector arrêté) :
  - Via API : `store.Vacuum();`
  - Via CLI : `octetledger db vacuum`
  - Résultat mesuré sur une base synthétique 10 jours / 10 interfaces (4 actives, 6 inactives) : `35,64 Mio` (v6) → `38,76 Mio` après migration (`8 906` pages libres = `34,79 Mio` réutilisables) → **`3,64 Mio`** après `VACUUM` (`0,29 s`, `-89,8 %` vs v6, intégrité et totaux exacts).

## 3. Remplacement des accès SQL directs

Les tables internes ont changé (`adapter_key`, `minute_epoch`, `day_epoch`, `captured_epoch_ms`, `WITHOUT ROWID`, `traffic_zero_span`). **Octelyo ne doit plus exécuter de requêtes SQL directes sur le schéma interne.**

Toutes les méthodes v0.13.0 restent présentes (`Collect`, `CollectCurrent`, `ReadBuckets(fromUtc)`, `ReadTotalReportRows(nowUtc)`, `GetStatus`, `ReadCollectionHistory`, `ApplyRetention`, `Backup`, `Restore`, `CheckIntegrity`, `Vacuum`).

### Nouvelles API publiques additives de `TrafficStore`

```csharp
// Bornes et état rapide (sans scan de l'historique)
DateTimeOffset? first = store.GetFirstAvailableDateUtc(includeDailyArchives: true);
DateTimeOffset? last  = store.GetLastAvailableDateUtc(includeDailyArchives: true);
TrafficHistoryBounds bounds = store.GetHistoryBounds();
IReadOnlyList<TrafficInterfaceSummary> interfaces = store.ListInterfaces();
CollectionStatusSnapshot status = store.GetCollectionStatus();
TrafficStorageStatistics stats = store.GetStorageStatistics();

// Lectures bornées, filtrées, paginées et streaming (annulables)
var filter = new TrafficQueryFilter(
    FromUtc: startUtc,
    ToUtc: endUtc,
    InterfaceIds: [interfaceId], // ID ou nom
    IncludeDailyArchives: true,
    IncludeZeroTraffic: true);   // false si l'UI n'affiche que les débits > 0

IReadOnlyList<TrafficBucket> range = store.ReadBucketsRange(filter, cancellationToken);
TrafficPage<TrafficBucket> page = store.ReadBucketsPage(filter, pageSize: 200, cursor: null, cancellationToken);

await foreach (var bucket in store.StreamBucketsAsync(filter, cancellationToken))
{
    // Libération immédiate des ressources SQLite en cas de break ou d'annulation.
}

// Agrégations SQL directes et périodes non mesurées
IReadOnlyList<TrafficReportRow> daily = store.QueryAggregated(
    TrafficAggregationGranularity.Day, // Hour, Day, Week, Month, Total
    filter,
    TimeZoneInfo.Local,
    cancellationToken);

IReadOnlyList<CollectionGap> gaps = store.ReadUnmeasuredPeriods(
    startUtc, endUtc, interfaceId: null, cancellationToken);

// Maintenance non bloquante (wal_checkpoint PASSIVE si WAL + PRAGMA optimize)
MaintenanceResult maintenance = store.RunMaintenance(checkpointWal: true, optimize: true);
```

## 4. Préservation des statistiques et de la sémantique réseau

- L'absence d'une ligne ne signifie **jamais** zéro trafic : les intervalles réellement mesurés à zéro sont stockés dans `traffic_zero_span` (bornés à 1 h UTC, jamais fusionnés au-delà de 90 s).
- Utilisez `NetworkInterfaceSelector.SelectPrimary(IEnumerable<NetworkInterfaceSample>, preferredInterfaceId)` pour bénéficier de l'exclusion automatique des esclaves SR-IOV Linux (`IFLA_MASTER` / `IFF_SLAVE`).
- `NetworkInterfaceSample.IsSlave` expose `IFF_SLAVE` et `MeasurementBoundaryRole.ExcludedSlave` identifie les esclaves exclus du total physique par défaut.
- Sur POSIX, `TrafficStore.Restore` refuse désormais les bases avec une transaction SQLite active (lecture ou écriture) ou un verrou `flock` actif. **Limite OS** : POSIX ne peut pas bloquer `rename()` contre une connexion externe tiers *inactive* sans transaction, et une fenêtre TOCTOU théorique existe entre la sonde SQLite et le remplacement atomique du fichier.

## 5. Benchmarks de référence (v0.14.0 vs v0.13.0, Windows x64)

| Scénario | Taille v0.13.0 | Taille v0.14.0 | `total-report` v0.14.0 |
|---|---:|---:|---:|
| `octelyo-profile-4d-10if` (4 actives, 6 inactives, 4 j) | 14,27 Mio | **1,65 Mio** (-88,4 %) | **51,2 ms** (vs 458,9 ms) |
| `octelyo-90d-10if-raw` (4 actives, 6 inactives, 90 j) | 321,59 Mio | **35,31 Mio** (-89,0 %) | **409,0 ms** (vs 5 816,5 ms) |
| `all-active-90d-10if` (pire cas, 0 inactive, 90 j) | ~321,6 Mio | **80,88 Mio** (-74,9 %) | **1 139,8 ms** |
| `all-idle-90d-20if` (20 inactives, 90 j) | — | **7,09 Mio** | **31,1 ms** |
| `retained-1y-20if` → `retained-5y-20if` (20 interfaces) | — | **66,91 → 68,74 Mio** (+1,83 Mio / 4 ans) | 719,9 → 1 390,3 ms |
| `GetHistoryBounds` / `GetCollectionStatus` (5 ans, 20 if) | — | — | **10,5 ms / 0,87 ms** |
