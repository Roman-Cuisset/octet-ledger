# Guide d'intégration Octelyo — `OctetLedger.Core` v0.14.0

Ce document résume les évolutions d'`OctetLedger.Core` v0.14.0 destinées au futur assistant d'intégration d'Octelyo (GPL-3.0). Aucune modification n'a été apportée au dépôt Octelyo.

## 1. Compatibilité et schéma SQLite

- **Licence** : MIT (compatible GPL-3.0 en conservant `LICENSE` et la notice de copyright).
- **Version du paquet** : `OctetLedger.Core` `0.14.0` (dépendance unique : `Microsoft.Data.Sqlite`).
- **Schéma SQLite** : **`user_version = 7`** (`application_id = OLDG`).
  - Migration automatique et transactionnelle depuis v1–v6 à l'ouverture de `TrafficStore`, avec sauvegarde préalable `.pre-v6-to-v7.bak`, vérification d'espace disque libre et contrôle des totaux avant/après.
  - Les versions v0.13.0 refusent d'ouvrir une base v7.
  - **Important** : l'adaptateur SQLite d'Octelyo **ne doit plus interroger directement les tables internes** (`traffic_minute`, `traffic_zero_span`, `collection_sample`), dont les colonnes ont changé (`adapter_key`, `minute_epoch`, `captured_epoch_ms`, `WITHOUT ROWID`). Utilisez exclusivement les nouvelles API publiques ci-dessous.

## 2. Nouvelles API publiques de `TrafficStore`

Toutes les méthodes existantes de v0.13.0 restent présentes (`Collect`, `CollectCurrent`, `ReadBuckets(fromUtc)`, `ReadTotalReportRows(nowUtc)`, `GetStatus`, `ReadCollectionHistory`, `ApplyRetention`, `Backup`, `Restore`, `CheckIntegrity`, `Vacuum`).

### Bornes et état rapide (sans scan de l'historique)
```csharp
DateTimeOffset? first = store.GetFirstAvailableDateUtc(includeDailyArchives: true);
DateTimeOffset? last  = store.GetLastAvailableDateUtc(includeDailyArchives: true);
TrafficHistoryBounds bounds = store.GetHistoryBounds();
IReadOnlyList<TrafficInterfaceSummary> interfaces = store.ListInterfaces();
CollectionStatusSnapshot status = store.GetCollectionStatus();
TrafficStorageStatistics stats = store.GetStorageStatistics();
```

### Lectures bornées, filtrées, paginées et streaming (annulables)
```csharp
var filter = new TrafficQueryFilter(
    FromUtc: startUtc,
    ToUtc: endUtc,
    InterfaceIds: [interfaceId], // ID ou nom
    IncludeDailyArchives: true,
    IncludeZeroTraffic: true);   // false si l'UI n'affiche que les débits > 0

// Borné en mémoire
IReadOnlyList<TrafficBucket> range = store.ReadBucketsRange(filter, cancellationToken);

// Pagination par curseur (keyset, sans OFFSET)
TrafficPage<TrafficBucket> page = store.ReadBucketsPage(filter, pageSize: 200, cursor: null, cancellationToken);

// Streaming progressif (libère immédiatement les ressources SQLite en cas de break/annulation)
await foreach (var bucket in store.StreamBucketsAsync(filter, cancellationToken))
{
    ...
}
```

### Agrégations SQL directes et périodes non mesurées
```csharp
IReadOnlyList<TrafficReportRow> daily = store.QueryAggregated(
    TrafficAggregationGranularity.Day, // Hour, Day, Week, Month, Total
    filter,
    TimeZoneInfo.Local,
    cancellationToken);

IReadOnlyList<CollectionGap> gaps = store.ReadUnmeasuredPeriods(
    startUtc,
    endUtc,
    interfaceId: null,
    cancellationToken);
```

### Maintenance non bloquante
```csharp
MaintenanceResult maintenance = store.RunMaintenance(checkpointWal: true, optimize: true);
```
Ne déclenche jamais de `VACUUM` automatique.

## 3. Fiabilité réseau (Linux / macOS / multi-VPN)

- Préférer `NetworkInterfaceSelector.SelectPrimary(IEnumerable<NetworkInterfaceSample>, preferredInterfaceId)` afin de bénéficier automatiquement de l'exclusion des esclaves SR-IOV Linux (`IFLA_MASTER` / `IFF_SLAVE`).
- `NetworkInterfaceSample.IsSlave` (nouveau paramètre optionnel, défaut `false`) expose le drapeau noyau Linux `IFF_SLAVE`.
- `MeasurementBoundaryRole.ExcludedSlave` identifie les interfaces esclaves exclues du total physique par défaut pour éviter le double comptage.
