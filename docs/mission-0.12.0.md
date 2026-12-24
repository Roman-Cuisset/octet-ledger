# OctetLedger 0.12.0 — Rapport de la mission 1

## 1. Résultat

La v0.12.0 est préparée localement pour la qualification finale. Les deux ZIP autonomes embarquent .NET 10.0.16 et le nouveau lanceur Windows. La CLI, le dashboard web embarqué, le collecteur indépendant et le schéma SQLite 6 sont conservés. La branche de départ `main` était propre, alignée sur `origin/main` et sur le tag `v0.11.1` au commit `423dcc8`. Les validations historiques de la v0.11.1 ont servi de référence sans être reprises comme preuves pour le candidat.

## 2. Collecteur Windows et migration

Une tâche planifiée associée à l’utilisateur interactif démarre le collecteur à la connexion et le vérifie chaque minute. Elle appelle un exécutable Win32 de 4 096 octets en x64 et de 5 120 octets en ARM64, embarqué dans `octetledger.exe` et copié dans le répertoire de données à l’enregistrement. Le lanceur est du sous-système Windows et crée les processus sans console ni héritage des flux de l’appelant. Le niveau de privilège de la tâche est `LeastPrivilege`. Le ZIP et WinGet continuent à distribuer un seul exécutable autonome. Le workflow optionnel de signature couvre désormais le lanceur embarqué et l’exécutable principal.

Les commandes d’installation, de démarrage, d’arrêt et de désinstallation sérialisent les interventions sur une même installation. Le verrou de l’instance de collecte et les vérifications du PID, de l’heure de création et du chemin réel de l’exécutable sont conservés. Le marqueur d’arrêt persistant est observé par notification du système de fichiers. Un arrêt volontaire survit au passage de la surveillance et à une reconnexion. En cas de panne du processus, la tâche relance la collecte lors de son contrôle suivant. La limite de trois minutes pour détecter un collecteur bloqué est conservée. La reprise après perte du processus passe désormais par la tâche à la minute, contre un délai nominal de cinq secondes lorsque l’ancien lanceur VBScript restait vivant.

Le ZIP migre les anciennes inscriptions pendant l’installation en place. Il remplace la tâche et retire les valeurs de démarrage OctetLedger et les deux fichiers `.vbs` historiques du profil, en conservant les réglages, les historiques et les sauvegardes. Avec l’alias WinGet par défaut, une commande de consultation de données ou `collector status` migre également l’inscription à la première utilisation du nouveau binaire. Le paquet portable WinGet remplace le binaire et l’alias sans exécuter OctetLedger. Une installation neuve demande `octetledger collector install`. Pour un lien personnalisé ou pour reprendre une collecte arrêtée avant la mise à niveau, la même commande réenregistre et démarre le collecteur. La désinstallation du collecteur précède celle du paquet portable.

Le premier essai d’installation a reproduit un dépassement de délai lorsque le nouveau collecteur héritait des flux redirigés de l’installateur. Le lanceur Win32 ferme cette possibilité via `CreateProcessW` sans héritage de handles. Le banc d’essai conserve ce parcours d’installation avec lecture complète de la sortie. Le script de mise à jour vérifie toujours le SHA-256 avant d’extraire le ZIP. Les protections de chemins, de remplacement de fichiers et de restauration restent en place. Le test de migration conserve le flux `Zone.Identifier` de la cible portable. Le test ZIP vérifie le retrait de la marque sur la copie installée et la préservation des autres flux.

L’ancienne dépendance reste citée dans les documents historiques et apparaît dans les tests qui préparent une ancienne installation. [Calendrier Microsoft de retrait de VBScript](https://techcommunity.microsoft.com/blog/windows-itpro-blog/vbscript-deprecation-timelines-and-next-steps/4148301) · [Échec historique en Windows Sandbox](https://github.com/Roman-Cuisset/octet-ledger/blob/main/docs/handoff-0.11.0.md#L60-L70)

## 3. SDK, runtime et dépendances

| Élément | Référence v0.11.1 | Candidat v0.12.0 |
|---|---|---|
| SDK utilisé pendant la mission | — | **10.0.405** x64, vérifié après téléchargement avec le SHA-512 Microsoft |
| Runtime intégré x64 | 10.0.15 | **10.0.16**, `System.Private.CoreLib` 10.0.1626.57010 |
| Runtime intégré ARM64 | 10.0.15 | **10.0.16**, `System.Private.CoreLib` 10.0.1626.57010 |
| Microsoft.Data.Sqlite et Microsoft.Data.Sqlite.Core | 10.0.12 | **10.0.16** |
| SQLitePCLRaw bundle, core, fournisseur et bibliothèque native | 2.1.12 | **2.1.14** |
| Bibliothèque native SQLite | 3.53.3 | **3.54.0** |
| Microsoft.Diagnostics.Tracing.TraceEvent | 3.2.6 | **3.2.6** |

Le runtime est `Microsoft.NETCore.App` pour les deux architectures. Les manifestes internes des quatre exécutables et leurs fichiers `System.Private.CoreLib.dll` ont été lus. En x64, la trace d’un vrai lancement confirme que les trois composants de l’hôte autonome annoncent 10.0.16. En ARM64, la vérification est statique et le PE cible `0xAA64`. Microsoft indiquait 10.0.16 comme dernier correctif stable de .NET 10 LTS pendant la mission. Il corrige notamment CVE-2026-133285. [Métadonnées officielles .NET 10](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json) · [Avis de sécurité Microsoft](https://github.com/dotnet/announcements/issues/529)

La restauration a audité les dépendances directes et transitives, et `dotnet list package --include-transitive --vulnerable` n’a remonté aucun avis pour les trois projets. La version native de SQLite a été lue en exécutant l’export `sqlite3_libversion` en x64 et inspectée dans le binaire en ARM64. TraceEvent et ses dépendances de diagnostic ont gardé leurs versions. `Microsoft.NET.ILLink.Tasks` 10.0.16 est un outil de compilation. [Notes SQLite 3.54.0](https://www.sqlite.org/releaselog/3_54_0.html)

## 4. Taille des distributions

| Mesure en octets | x64 0.11.1 officiel | x64 0.12.0 local | ARM64 0.11.1 officiel | ARM64 0.12.0 local |
|---|---:|---:|---:|---:|
| ZIP | 36 858 491 | 35 553 096 | 36 090 425 | 34 939 867 |
| Total extrait du ZIP | 82 719 498 | 82 752 964 | 94 471 942 | 94 504 402 |
| Exécutable autonome | 82 678 205 | 82 710 973 | 94 430 649 | 94 462 411 |
| Fichiers du pack .NET dans l’exécutable | 63 196 456 | 63 195 976 | 71 687 664 | 71 691 120 |

Les gains du ZIP sont de **1 305 395 octets en x64 (3,54 %)** et **1 150 558 octets en ARM64 (3,19 %)**. La taille extraite augmente de 33 466 octets en x64 et de 32 460 octets en ARM64. Sur les mêmes fichiers 0.12.0, le mode ZIP `SmallestSize` économise 1 319 984 octets en x64 et 1 170 213 octets en ARM64 par rapport au mode `Optimal`. Les paquets conservent neuf fichiers et excluent les symboles de débogage. Les trois ressources du dashboard totalisent 33 124 octets et restent embarquées une seule fois.

L’hôte natif .NET ajoute environ 10,0 Mo en x64 et 10,5 Mo en ARM64 aux bibliothèques comptées dans le tableau. TraceEvent pèse 3,32 Mo. La DLL SQLite pèse 2,01 Mo en x64 et 1,83 Mo en ARM64. `msdia140.dll`, livré avec la chaîne de diagnostic ETW, représente 2,26 Mo en x64 et 5,19 Mo en ARM64. Ces dépendances sont conservées pour la compatibilité des fonctions de diagnostic et de capture.

La compression s’applique uniquement au ZIP standard. Le code et les DLL extraits gardent leur format d’exécution. La compression interne du bundle, le trimming et Native AOT ont été écartés pour ce candidat. La sérialisation JSON de modèles dynamiques et l’intégration ETW demanderaient une validation spécifique de ces modes. Les distributions restent autonomes sans packer. [Actifs officiels v0.11.1](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.11.1)

## 5. Performances x64

Le benchmark local compare les exécutables autonomes sur le même hôte, chacun dans un profil temporaire. Le collecteur lit les compteurs réseau de l’hôte et utilise une base de test. Les durées de commandes donnent la médiane des cinq passages après chauffe. CPU, mémoire et changements de contexte sont des mesures d’un seul intervalle de 65 secondes par version, collecte comprise.

| Indicateur | 0.11.1 | 0.12.0 |
|---|---:|---:|
| Lancement direct du worker à première collecte | 700 ms | 639 ms |
| Arrêt via marqueur, médiane | 58 ms | 65 ms |
| Arrêt via marqueur pendant le passage long | 908 ms | 33 ms |
| Intervalle réel entre deux collectes | 60,61 s | 60,15 s |
| Temps CPU du worker sur 65 s | 687,5 ms | 375 ms |
| Changements de contexte sur 65 s | 1 832 | 159 |
| Mémoire résidente du worker | 42,43 Mio | 43,55 Mio |
| Mémoire privée du worker | 10,95 Mio | 12,03 Mio |
| `collect` avec démarrage CLI | 581 ms | 533 ms |
| `total --json` avec démarrage CLI | 430 ms | 414 ms |

Le passage de la scrutation toutes les secondes à la notification d’arrêt explique la baisse des réveils. L’intervalle de collecte reste de 60 secondes. Les petites différences sur les commandes et la mémoire sont à relire avec la variabilité de l’hôte. Le benchmark du worker écarte le coût du Planificateur et de l’installation. La session isolée valide ces parcours séparément. Le code de stockage, sa cadence d’écriture, la rétention et le dashboard n’ont pas nécessité d’optimisation supplémentaire dans cette mission.

## 6. Réutilisation du moteur

`OctetLedger.Core` contient déjà la lecture des compteurs, la sélection d’interfaces, `TrafficStore`, les règles de conservation, les sauvegardes, le calcul des rapports, l’historique, les paramètres et la supervision du collecteur. La CLI assemble les commandes, la présentation, le serveur HTTP local du dashboard et la session ETW à la demande. Une future application peut référencer `OctetLedger.Core` et utiliser `TrafficStore` avec le chemin explicite d’une base existante pour afficher les rapports. Elle peut piloter le collecteur existant via la CLI et lire les agrégats ETW via `ApplicationTrafficStore`. Les colonnes et transactions SQLite restent communes.

Le collecteur installé demeure le propriétaire de la collecte automatique. Une interface réutilisant le moteur ouvre ses propres connexions courtes pour les lectures et laisse le collecteur effectuer les captures. `CollectCurrent` acquiert la transaction d’écriture avant de lire les compteurs. Les opérations de restauration ou de remplacement de base doivent arrêter le collecteur et fermer les lecteurs concernés comme le fait la CLI. La couche ETW et le dashboard pourront continuer à passer par les commandes existantes. La séparation actuelle suffit pour ce réemploi.

## 7. Git et livrables

Les modifications restent dans le répertoire de travail de `main`, au-dessus de `423dcc8`. Elles couvrent le lanceur et le cycle de vie, la configuration .NET et NuGet, l’empaquetage, le chemin de signature, les scripts de validation et la documentation. Les ZIP non signés, les SHA-256, les mesures, les TRX et les preuves Windows Sandbox sont dans `artifacts/mission-0.12.0/`. Les manifestes WinGet de prépublication utilisent les empreintes des ZIP locaux. La publication finale doit y reporter les empreintes des actifs effectivement publiés. Aucun push, merge, tag distant, release ou PR WinGet n’a été effectué.

| Archive locale | SHA-256 |
|---|---|
| `OctetLedger-0.12.0-win-x64.zip` | `92b8dae0bb4debdfb52eaa4a43b29b559cbf6b66ecfb927ce048f3572a719189` |
| `OctetLedger-0.12.0-win-arm64.zip` | `b54406d1ecb2cb39b739b7edb76dd9d585743962b642669917184d81dbbfced9` |

## 8. Validation et qualification restante

| Contrôle | Résultat de la mission 1 |
|---|---|
| Suite Release x64 et format | **246 réussis, 0 échec, 0 ignoré**, dont les essais Chromium du dashboard. `dotnet format --verify-no-changes --no-restore` réussi. |
| Build autonome x64 | **Réussi** avec MSVC pour le lanceur, SDK .NET 10.0.405 et démarrage du paquet sur Windows x64. |
| Build autonome ARM64 | **Réussi en compilation croisée** avec LLVM-MinGW pour le lanceur et SDK .NET 10.0.405. Le PE, le runtime interne et l’intégrité du ZIP ont été vérifiés. |
| Cycle de vie du ZIP x64 dans Windows Sandbox | **23 étapes réussies** avec WSH désactivé, dont installation neuve, marque Internet, unicité, arrêts volontaires, mise à jour, rejets de candidats, retour arrière, désinstallation et conservation des données. La reprise observée après arrêt forcé a pris **59,72 s**. Le watchdog a remplacé le worker suspendu et la collecte a repris. |
| Migration du ZIP officiel 0.11.1 | **Réussie** sous Windows Sandbox x64 avec Windows Script Host désactivé dans l’invité. Les inscriptions historiques ont été produites par l’ancien binaire. Données SQLite, empreinte des réglages, réenregistrement, démarrage, arrêt et désinstallation ont été vérifiés. |
| Retour à 0.11.1 avec WSH désactivé | L’ancien binaire n’a pas pu redémarrer son collecteur. Le script a rejeté le retour arrière et restauré le binaire et le collecteur 0.12.0 avec les réglages et l’historique conservés. |
| Alias portable sur NTFS | **Réussi**, avec changement de cible de l’alias, migration de la tâche à la première consultation, démarrage et préservation du flux `Zone.Identifier`. Ce scénario reproduit le layout portable avec un lien réel. |
| Manifestes WinGet | **Validés** localement par `winget validate` avec les empreintes des ZIP de développement. |
| Migration avec le client WinGet 1.30.320 | **Réussie avec `winget upgrade --manifest`** dans l’invité x64 avec WSH désactivé et l’index Microsoft signé. Le client a installé la 0.11.1 officielle, mis à niveau l’alias avec le ZIP 0.12.0 vérifié, puis `collector status` a migré le collecteur. WinGet a retiré le paquet après l’arrêt et la désinscription du collecteur. Les réglages et la base sont restés intacts. Un essai séparé avait également réussi la mise à niveau via `winget install --manifest` hors ligne. |
| Installation neuve et désinstallation WinGet x64 | **Réussies** avec WSH désactivé dans un second invité et le manifeste local. Le client a vérifié le hash et analysé le ZIP. L’alias a lancé la 0.12.0 et le collecteur a effectué sa première collecte dans un profil vierge. Après provisionnement de l’index WinGet Microsoft signé dans l’invité, `winget uninstall --manifest` a supprimé l’alias et conservé la base de contrôle. |
| Intégrité et cohérence des distributions | **Réussies** pour les deux ZIP. SHA-256 recalculés, lecture intégrale de l’archive, neuf fichiers comparés au build et aux sources, architecture du binaire et du lanceur vérifiée. `git diff --check` et la syntaxe des onze scripts sous Windows PowerShell 5.1 et PowerShell 7 sont passés. |

Les premiers essais WinGet ont rencontré un catalogue absent de Windows Sandbox. La désinstallation et `winget upgrade` ont abouti après installation de l’index officiel Microsoft signé et utilisation de ce cache dans l’invité. La désactivation de WSH, les réglages WinGet de test et les installations ont été limités aux invités jetables. [Dépannage officiel du catalogue WinGet](https://github.com/microsoft/winget-cli/blob/master/doc/troubleshooting/README.md)

Preuves locales principales. [Tests Release](../artifacts/mission-0.12.0/tests/release-final-win-x64.trx) · [Cycle complet ZIP](../artifacts/mission-0.12.0/sandbox-evidence/lifecycle-final-no-vbscript-x64.json) · [Migration du ZIP officiel](../artifacts/mission-0.12.0/sandbox-evidence/upgrade-no-vbscript-x64.json) · [Mise à niveau WinGet](../artifacts/mission-0.12.0/sandbox-winget-fresh/winget-catalog-upgrade-x64.json) · [Désinstallation WinGet après installation neuve](../artifacts/mission-0.12.0/sandbox-winget-fresh/winget-index-uninstall-x64.json)

Pour la publication, les contrôles bloquants restent les validations natives de la mission 2, notamment le compte standard, la reconnexion et ARM64. L’optimisation marginale de quelques DLL et les variantes de publication constituent des pistes facultatives. Le traitement des archives et les commandes d’export, de budget, de diagnostic, de sauvegarde et de restauration ont des tests Release. La capture ETW réelle sur une interface et la signature avec certificat de publication doivent encore être vérifiées sur la configuration de qualification.

### Vérifications de mission 2

1. Sur Windows x64 et ARM64 natifs, avec comptes standard et VBScript indisponible, installer les ZIP, lancer la CLI et vérifier l’absence de fenêtre, l’état du collecteur, le runtime réel et deux collectes consécutives.
2. Migrer une 0.11.1 effectivement installée, via ZIP et WinGet, avec une base de contrôle et des réglages connus. Contrôler les données, la disparition des anciennes inscriptions et le lien portable. Vérifier WinGet avec le manifeste local puis avec les empreintes des actifs effectivement publiés.
3. Fermer et rouvrir la session Windows. Vérifier la reprise d’un collecteur actif, le maintien de l’arrêt volontaire, la récupération après panne ou blocage, l’unicité et la désinstallation par les deux parcours.
4. Tester la mise à jour de bout en bout avec un ZIP et un SHA-256 correspondant, le refus d’une empreinte différente et les retours arrière autorisés. Rejouer la récupération du candidat lorsque la 0.11.1 est incapable de démarrer sur la machine de test.
5. Confirmer les exports, les budgets, le dashboard, l’historique et la capture ETW réelle. Vérifier les protections Windows habituelles lors de l’installation et répéter les mesures sur les deux architectures, avec des conditions et une charge comparables.
