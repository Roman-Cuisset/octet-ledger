# OctetLedger 0.12.0 — Qualification finale (mission 2)

## Verdict de publication

**GO pour la publication des deux ZIP qualifiés à l’identique.** Le ZIP ARM64 a été utilisé tel quel sur `windows-11-arm`. La CI a confirmé l’architecture du PE et du processus, le runtime .NET 10.0.16, le dashboard, les **246 tests Release**, les **23 étapes du cycle de vie** et les **5 étapes de migration**. Le ZIP x64 et ses preuves restent ceux des missions 1 et 2. Aucun défaut bloquant du produit n’a été constaté.

Le [premier run](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/51427558365) a validé le ZIP, la CLI, le dashboard et la suite Release. Le workflow avait retransmis le code non nul attendu de la sonde WSH, ce qui a interrompu les étapes suivantes. La correction s’est limitée au workflow. Le [run ciblé](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/51428270009) a ensuite réussi le cycle de vie et la migration avec WSH désactivé, sans reconstruire le candidat ni relancer la suite Release.

## Matrice des validations

Les preuves de la mission 1 ont été reprises après vérification des SHA-256 des deux ZIP. Les colonnes distinguent la provenance et l’architecture des essais. [Rapport de la mission 1](mission-0.12.0.md)

| Contrôle | Windows x64 | Windows ARM64 |
|---|---|---|
| Suite Release, CLI et dashboard Chromium | Mission 1, **246/246**. | GitHub Actions, **246/246**. Le dashboard et son API répondent aussi en HTTP 200 dans le ZIP exact. |
| ZIP neuf, collecte, démarrage, arrêt, unicité, récupération et désinstallation | Mission 1, **23/23** étapes dans Windows Sandbox. WSH désactivé, relance après crash mesurée à **59,72 s**. | GitHub Actions, **23/23** étapes avec WSH désactivé. Relance après crash mesurée à **60,02 s**. |
| Installation ZIP et première collecte sous compte standard | Mission 2, réussies sans SID Administrateurs dans le jeton du processus et avec WSH désactivé. Le contrôle Windows n’a signalé aucune fenêtre de console visible pour le collecteur. Le deuxième processus a quitté avec le code 3. | Non exécutées. |
| Redémarrage réel de Windows | Mission 2, reprise automatique et conservation des données dans la session du compte intégré de Windows Sandbox. L’essai avec une session ouverte directement sous compte standard reste à faire. | Non exécuté. |
| Déconnexion et nouvelle connexion sans redémarrer Windows | Mission 2, reprise automatique dans la nouvelle session du compte intégré de Windows Sandbox, avec collecteur et bureau de nouveaux PID et base préservée. L’essai sous compte standard reste à faire. | Non exécutées. |
| Migration du ZIP officiel 0.11.1 | Mission 1, réussie avec WSH désactivé, historique et réglages préservés. | GitHub Actions, **5/5** étapes. Anciennes inscriptions supprimées, historique SQLite et réglages conservés. |
| WinGet local, installation neuve, mise à niveau depuis 0.11.1 et désinstallation | Mission 1, réussies avec WinGet 1.30.320 et `winget upgrade --manifest`. L’alias portable et les cas `Zone.Identifier` ont été vérifiés. | L’alias NTFS, le changement de cible, la migration du collecteur et la conservation de `Zone.Identifier` ont réussi en CI. Le client WinGet complet reste non exécuté sur cette architecture. |
| Mise à jour intégrée, SHA-256 faux et SHA-256 exact | Mission 2, les deux scénarios ont réussi avec les assemblies exactes de l’updater 0.11.1 et un transport HTTP de test. | Suite Release et mise à jour par le script du ZIP validées. La simulation HTTP de bout en bout reste propre à x64. |
| Retour arrière 0.11.1 avec moteur VBScript indisponible | Mission 1, rejet du retour arrière et rétablissement du collecteur et du binaire 0.12.0. Base et paramètres conservés. | Même comportement confirmé en CI, avec reprise du candidat et conservation des données. |
| Retour arrière 0.11.1 avec moteur VBScript disponible | Non exécuté. La sonde de l’invité renvoie « There is no script engine for file extension .vbs ». | Non exécuté. |
| Taille, SHA-256, PE et runtime du paquet autonome | Vérification du candidat et preuves d’exécution du runtime en mission 1. | PE `0xAA64`, processus ARM64 natif et runtime 10.0.16 confirmés par l’exécution du ZIP exact en CI. |

[Tests Release ARM64](../artifacts/mission-0.12.0-ci/run-51427558365/release-win-arm64.trx) · [Identité du ZIP et du processus](../artifacts/mission-0.12.0-ci/run-51427558365/package.json) · [Cycle de vie ARM64](../artifacts/mission-0.12.0-ci/run-51428270009/lifecycle-win-arm64.json) · [Migration ARM64](../artifacts/mission-0.12.0-ci/run-51428270009/upgrade-win-arm64.json)

## Compte standard et session Windows

L’installateur du ZIP a travaillé dans le profil du compte local standard `OctetLedgerQA`. Le candidat exact a effectué sa collecte, la tâche appartient à l’utilisateur avec niveau `Limited`, le deuxième collecteur a refusé le verrou et le contrôle SQLite a retrouvé les données synthétiques ainsi que l’empreinte des réglages. Une sonde Windows s’est attachée à la console du processus et a constaté qu’aucune fenêtre de console n’était visible. Le démarrage explicite, l’arrêt et la désinstallation ont également réussi sous ce compte, sans processus ni tâche orphelins et avec SQLite et les réglages intacts. [Installation sous compte standard](../artifacts/mission-0.12.0-qualification/standard/Install.json) · [Démarrage, arrêt et désinstallation](../artifacts/mission-0.12.0-qualification/standard/Cleanup.json)

Le processus standard a été lancé avec des identifiants distincts au sein de la session interactive de `WDAGUtilityAccount`. Après arrêt brutal du collecteur de ce compte secondaire, aucune collecte n’a repris dans les 85 secondes et le planificateur a renvoyé `0x00041303`, indiquant que la tâche n’avait jamais été exécutée. Le démarrage automatique dans une session Windows ouverte directement sous le compte standard reste à qualifier. Au redémarrage, Windows Sandbox réattribue un jeton administrateur à son compte intégré. Les transitions de session avec ce compte sont donc distinctes des essais d’utilisation sous compte standard. [Constantes du Planificateur de tâches Windows](https://learn.microsoft.com/windows/win32/taskschd/task-scheduler-error-and-success-constants)

Le redémarrage a changé l’heure de démarrage Windows de 19 h 46 min 31 s UTC à 20 h 00 min 10 s UTC. Après réouverture du bureau à 20 h 04 min 07 s UTC, le nouveau processus a effectué une collecte à 20 h 04 min 10 s UTC sans commande de démarrage. Son propriétaire et sa session correspondaient au bureau. Le binaire, la base et les réglages ont été contrôlés après la reprise. [Preuve après redémarrage](../artifacts/mission-0.12.0-qualification/standard/Session-Reboot.json)

La déconnexion suivante a fermé la session 1. La nouvelle session 2 est apparue à 20 h 04 min 59 s UTC, avec la même heure de démarrage Windows. Un nouveau collecteur y a produit une collecte à 20 h 05 min 01 s UTC, sans commande de démarrage. Le contrôle d’intégrité et le test de conservation de la base et des réglages ont passé. [Preuve après déconnexion et reconnexion](../artifacts/mission-0.12.0-qualification/standard/Session-Logoff.json)

## Installation, mise à jour et conservation des données

Le test intégré a chargé `octetledger.dll` et `OctetLedger.Core.dll` extraites du ZIP officiel x64 0.11.1. Il a fourni des réponses HTTP déterministes au gestionnaire du client depuis une fixture locale. Les validations d’URL, de manifeste, de SHA-256, d’extraction, de version du binaire et le lancement de l’installateur sont ceux du code d’origine. L’installateur PowerShell, la permutation des binaires, la première collecte du candidat et la conservation des données ont réellement été exécutés. Le cas négatif a rejeté une empreinte différente et préservé le binaire installé, les données et les réglages. Le cas positif a installé le ZIP exact 0.12.0, gardé le binaire officiel 0.11.1 comme sauvegarde et passé le contrôle d’intégrité SQLite avec les mêmes données et la même empreinte des réglages. L’échange HTTPS avec une release candidate publiée reste à vérifier en conditions réelles de diffusion. [Preuve mise à jour intégrée](../artifacts/mission-0.12.0-qualification/standard/update/integrated-update.json)

Le collecteur de la 0.11.1 dépend de VBScript pour redémarrer après restauration. Quand WSH est indisponible, les tests x64 et ARM64 confirment le rejet du retour à 0.11.1 et la restauration du binaire et de la collecte 0.12.0. Le retour fonctionnel dans un environnement équipé de l’ancien moteur reste non exécuté. [Preuve x64](../artifacts/mission-0.12.0/sandbox-evidence/upgrade-no-vbscript-x64.json) · [Preuve ARM64](../artifacts/mission-0.12.0-ci/run-51428270009/upgrade-win-arm64.json)

## Performances x64 et réutilisation du moteur

Les mesures de la mission 1 comparent les exécutables autonomes sur le même hôte x64. Les temps d’arrêt et de démarrage portent sur le processus de collecte lancé directement. Les trois mesures de CPU et les valeurs de mémoire sont des observations locales, avec une fenêtre par version et par protocole.

| Mesure | 0.11.1 x64 | 0.12.0 x64 |
|---|---:|---:|
| Première collecte, médiane | 700 ms | 639 ms |
| Arrêt propre, médiane | 58 ms | 65 ms |
| Temps CPU sur 65 s de collecte | 687,5 ms | 375 ms |
| Mémoire résidente, observation de la mission 1 | 42,43 Mio | 43,55 Mio |
| Mémoire privée, observation de la mission 1 | 10,95 Mio | 12,03 Mio |
| CPU du processus sur 45 s sans collecte, mission 2 | 171,875 ms | 0 ms mesuré |
| CPU sur une fenêtre comprenant une collecte, mission 2 | 468,75 ms sur 7,11 s | 312,5 ms sur 6,58 s |
| Intervalle réel entre relevés, mission 2 | 60,83 s | 60,22 s |

Ces relevés x64 ne montrent pas de régression significative de la collecte ou des commandes usuelles. Le résultat CPU de 0 ms est limité à la résolution des compteurs Windows et à la fenêtre observée. Le changement de délai de reprise après crash reste celui documenté en mission 1. Les performances ARM64 restent à mesurer sur matériel natif. [Mesures CPU mission 2](../artifacts/mission-0.12.0-qualification/cpu-split-x64.json)

`OctetLedger.Core` porte le stockage, les rapports, la sélection d’interfaces, les sauvegardes et les paramètres. La CLI assemble l’usage interactif, le serveur du dashboard local et la capture ETW à la demande. Une application graphique distincte peut référencer le moteur et lire ses rapports via `TrafficStore` en fournissant un chemin explicite, puis piloter le collecteur existant via la CLI. Les captures persistent dans les mêmes transactions et le collecteur installé conserve la propriété de la collecte automatique.

## Candidat local et publication

| ZIP | Taille exacte | SHA-256 | Runtime intégré |
|---|---:|---|---|
| `OctetLedger-0.12.0-win-x64.zip` | 35 553 096 octets | `92b8dae0bb4debdfb52eaa4a43b29b559cbf6b66ecfb927ce048f3572a719189` | Microsoft.NETCore.App **10.0.16** x64 |
| `OctetLedger-0.12.0-win-arm64.zip` | 34 939 867 octets | `b54406d1ecb2cb39b739b7edb76dd9d585743962b642669917184d81dbbfced9` | Microsoft.NETCore.App **10.0.16** ARM64 |

Les tailles restent respectivement inférieures de **3,54 %** et **3,19 %** à celles des ZIP officiels 0.11.1. Le SDK de construction est **10.0.405**. Le produit, les notes de version, les noms des paquets et le manifeste se rapportent à **0.12.0**. Les seules références aux deux fichiers `.vbs` dans le code livré servent à nettoyer l’installation historique. Les deux ZIP et leurs fichiers `.sha256` sont dans `artifacts/mission-0.12.0/packages/`, les manifestes locaux dans `artifacts/mission-0.12.0/winget/0.12.0/` et les preuves de cette mission dans `artifacts/mission-0.12.0-qualification/`.

Le workflow GitHub de publication reconstruit les exécutables depuis le tag et peut les signer. La recommandation porte sur les fichiers qualifiés à l’identique. Toute reconstruction ou signature doit être suivie d’un contrôle des nouveaux artefacts et du report de leurs empreintes effectives dans WinGet. La [branche de qualification](https://github.com/Roman-Cuisset/octet-ledger/tree/qualification/0.12.0-arm64) contient le commit source `6cdda2a` et, dans des commits distincts, le ZIP utilisé comme entrée de CI et le workflow de qualification. Aucune release, fusion dans `main` ou PR WinGet n’a été créée.

Le dépôt principal reste sur `main`, à `423dcc8`, avec les modifications locales de la mission 1 et ce rapport. La branche GitHub a été préparée dans une copie isolée. Aucun correctif produit ni reconstruction des ZIP n’a été nécessaire pendant la qualification. La CI a compilé la suite de tests et la fixture ARM64. Les validations x64 ont été réutilisées et Windows Sandbox est resté arrêté pendant la reprise sur GitHub Actions.

## Limites de la qualification

- Le cycle complet du client WinGet est prouvé en x64. Sur ARM64, le ZIP, l’alias portable réel et le traitement de `Zone.Identifier` sont qualifiés. Le déploiement via le catalogue publié reste à vérifier lorsque les actifs seront disponibles.
- La reconnexion et le redémarrage ont été observés sur le compte intégré de l’invité x64. L’usage en compte standard a été vérifié séparément. Une ouverture de session standard complète, une reconnexion ARM64 et une observation visuelle ARM64 restent hors des preuves de la CI. Le déclenchement périodique réel du watchdog ARM64 a été vérifié.
- Le retour à 0.11.1 avec VBScript disponible et une comparaison de performances ARM64 à charge contrôlée restent non exécutés. Le repli sûr en l’absence du moteur historique est établi sur les deux architectures. Ces limites ne constituent pas un défaut bloquant pour les ZIP qualifiés.
