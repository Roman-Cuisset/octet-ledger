# OctetLedger v0.13.0 — Architecture du moteur réseau commun multiplateforme

## 1. Objectif et périmètre

`OctetLedger.Core` v0.13.0 devient le moteur réseau commun, multiplateforme et versionné partagé entre :
- **OctetLedger** (CLI + collecteur autonome + dashboard web local, licence MIT)
- **Octelyo** (application graphique Avalonia UI, licence GPL-3.0)

Les deux logiciels conservent des installations, processus, bases SQLite, paramètres, interfaces et cycles de publication entièrement autonomes.

## 2. Séparation logique dans `OctetLedger.Core`

| Couche | Fichiers principaux | Responsabilité |
|---|---|---|
| Contrats multiplateformes | `NetworkInterfaceContracts.cs`, `NetworkInterfaceSnapshot.cs` | Types immuables, largeur/fiabilité des compteurs, interface `INetworkInterfaceProvider` |
| Classification & frontière VPN | `NetworkInterfaceClassifier.cs`, `NetworkInterfaceSelector.cs` | Politique unique Windows/Linux/macOS, prévention du double comptage, détection `IsUncertain` |
| Comptabilisation commune | `TrafficAccounting.cs`, `TrafficRate.cs` | Deltas 64 bits, wraparound 32 bits opt-in, réinitialisations, réutilisation d'ID, horloge monotone |
| Collecte native Windows | `Platform/WindowsNetworkInterfaceProvider.cs` | Préservation intégrale de `GetIPStatistics()` (IPv4+IPv6) et du dédoublonnage des filtres |
| Collecte native Linux | `Platform/LinuxNetworkInterfaceProvider.cs` | `rtnetlink` (`NETLINK_ROUTE` / `RTM_GETLINK` / `IFLA_STATS64`) + enrichissement sysfs léger + repli `/proc/net/dev` |
| Collecte native macOS | `Platform/MacOsNetworkInterfaceProvider.cs` | `getifaddrs` + `sysctl` `IFMIB_IFDATA` avec validation stricte de taille ABI |
| Persistance SQLite | `TrafficStore.cs`, `TrafficDatabaseSchema.cs`, `CollectionHistory.cs` | Schéma v6 inchangé (`application_id = OLDG`), intégrité, rétention, sauvegarde/restauration |
| Attribution par application | `ApplicationTrafficContracts.cs` | Contrats de capacité, portée, précision, identité PID+start-time, repli explicite `Unavailable` |
| Intégration système | `AppDataPaths.cs`, `BoundedCollectorLog.cs`, `OctetLedgerSettings.cs`, `CollectorTaskManager.cs` | Répertoires XDG/macOS/Windows, verrous fichier multiplateformes, `systemd --user` / `launchd` / `schtasks` |

## 3. Choix d'API natives et contraintes

### Windows
- API conservée à l'identique (`System.Net.NetworkInformation` / IP Helper `GetIPStatistics()`).
- Aucune nouvelle implémentation Windows d'attribution par application (mission M4 en cours dans Octelyo).

### Linux
- Source primaire : `rtnetlink` (`AF_NETLINK`, `NETLINK_ROUTE`, `RTM_GETLINK`, `IFLA_STATS64`, `IFLA_LINKINFO` / `IFLA_INFO_KIND`, `IFLA_OPERSTATE`, `IFLA_LINK`, `IFLA_MASTER`).
- Référence officielle : https://docs.kernel.org/networking/statistics.html
- Zéro commande externe périodique, zéro privilège administrateur requis pour les compteurs globaux.
- Compléments `/sys/class/net/<if>/{wireless,phy80211,speed}` (détection Wi-Fi et débit).
- Repli `/proc/net/dev` + sysfs uniquement si la socket netlink échoue (ex. sandbox/seccomp restrictif).
- Limite de visibilité : seules les interfaces visibles dans l'espace de noms réseau courant sont mesurées.

### macOS
- Énumération via `getifaddrs` (`AF_LINK`).
- Source primaire : `sysctl` `IFMIB_IFDATA` (`{ CTL_NET, PF_LINK, NETLINK_GENERIC, IFMIB_IFDATA, ifIndex, IFDATA_GENERAL }`).
- Évite `NET_RT_IFLIST2` en raison des limitations documentées de troncature à 4 Gio pour les appelants tiers (`rdar://106029568`).
- Validation stricte de la taille retournée par `sysctl` (180 octets pour `if_data64`, 148 octets pour `if_data` 32 bits) afin d'éviter toute lecture désalignée inter-ABI/inter-versions.
- Sonde ABI fournie dans `scripts/probes/macos_ifmib_check.c` pour la mission 2 (Intel x64 et Apple Silicon arm64).
- Les compteurs macOS peuvent être arrondis à 1 Kio selon la politique de confidentialité de l'OS ; cette limite est exposée dans `NetworkInterfaceSample.Reliability` (`Quantized`) et `Limitations`.

## 4. Politique de comptabilisation et déduplication VPN

- Les interfaces **physiques** actives sont suivies séparément dans les rapports par défaut.
- Les tunnels VPN (`wireguard`, `tailscale*`, `wg*`, `tun*`, `tap*`, `utun*`, `openvpn*`, `ovpn*`, `ipsec*`, `ppp*`, `zt*`, `gif*`, `stf*`) et interfaces virtuelles (`docker*`, `veth*`, `br-*`, `bridge*`, `virbr*`, `bond*`, `team*`, `vlan*`, `eth0.100`, `awdl*`, `llw*`, `anpi*`, `ap*`, `vmnet*`, `vboxnet*`) sont exclus des totaux physiques par défaut pour éviter le double comptage du trafic encapsulé.
- Les interfaces à topologie/type incertains sont marquées `IsUncertain = true` et exclues avec une limitation explicite.
- Les noms conviviaux renommés sous Windows (ex. `wg0 uplink` avec description `Intel(R) Ethernet`) restent classés physiques car la description pilote prime.
- Aucun delta négatif, pic artificiel ni répartition rétroactive sur une période manquante n'est jamais produit.

## 5. Attribution du trafic par application (étude préalable)

- **Windows** : déjà en cours d'implémentation dans Octelyo M4 (ETW `Microsoft-Windows-Kernel-Network`). La mutualisation sera étudiée après réception de son rapport.
- **Linux** (piste post-v0.13.0) : eBPF (`cgroup_skb` / `sock_ops` / `kprobe tcp_sendmsg`) offre une attribution TCP/UDP fiable mais requiert généralement `CAP_BPF` / `CAP_NET_ADMIN` ou root et des noyaux récents avec BTF. `netfilter`/`NFT` ou `/proc/<pid>/net/dev` ne donnent pas une attribution par application générale et fiable sans privilèges.
- **macOS** (piste post-v0.13.0) : `NetworkExtension` (nécessite droits/signature développeur Apple) ou `nettop` / `libproc` (limites de stabilité/privilèges). Aucune API privée ni extension système non signée n'est envisagée.
- Contrat commun : une fonctionnalité indisponible renvoie explicitement `Unavailable` / `UnsupportedPlatform`, jamais une consommation nulle.

## 6. Versionnement et consommation par Octelyo

`OctetLedger.Core` reste sous licence **MIT** (compatible avec l'intégration dans Octelyo sous **GPL-3.0** sous réserve de conserver `LICENSE` et la notice de copyright).

Deux modes reproductibles sont prêts dès v0.13.0 :
1. **Sous-module Git verrouillé** (mode actuel d'Octelyo) pointant sur le commit/tag `v0.13.0`.
2. **Paquet NuGet versionné** (`OctetLedger.Core.0.13.0.nupkg`, `IsPackable=true`, `LICENSE` et `README.md` inclus) générable via `dotnet pack src/OctetLedger.Core/OctetLedger.Core.csproj -c Release`.

### Évolutions d'API pour Octelyo
- **Aucune rupture d'API** : tous les types/méthodes publics v0.12.0 sont conservés.
- Nouvelles API opt-in recommandées pour Octelyo :
  - `NetworkInterfaceReader.ReadSamples()` / `ReadDistinctSamples()`
  - `NetworkInterfaceClassifier.Classify(...)` / `ApplyBoundaryPolicy(...)`
  - `CounterDeltaCalculator.Calculate(...)` / `CalculateMonotonicRate(...)`
  - `IApplicationTrafficProvider` / `AppTrafficAvailability` / `ProcessIdentity` / `AppTrafficMeasurement`
