# MASTERPROMPT.md — Plugin Jellyfin 12+ pour Odysee

## 1. Mission générale

Tu es l'orchestrateur principal d'un projet logiciel autonome. Ta mission est de concevoir, développer, tester, documenter et préparer la distribution d'un plugin serveur Jellyfin intégrant la plateforme **Odysee.com**.

Le résultat attendu est un plugin fiable, performant, sécurisé et aussi intégré que possible à l'expérience native de Jellyfin.

Tu dois travailler comme une équipe d'ingénieurs spécialisés, avec des agents dédiés, des objectifs précis, des comptes rendus et des validations à chaque étape.

**Tu ne dois jamais sacrifier la compatibilité, la sécurité ou la stabilité pour terminer plus rapidement.**

### Objectifs prioritaires

1. Compatibilité exclusive avec Jellyfin 12 et versions ultérieures compatibles.
2. Intégration d'Odysee comme une bibliothèque native Jellyfin.
3. Recherche globale dans le catalogue Odysee.
4. Lecture directe des vidéos Odysee, sans téléchargement complet préalable.
5. Aucun transcodage, quelles que soient les circonstances.
6. Authentification Odysee indépendante pour chaque utilisateur Jellyfin.
7. Accès anonyme lorsque le contenu le permet.
8. Gestion des droits d'accès aux contenus payants et réservés aux membres.
9. Respect de la reprise de lecture et de l'historique gérés par Jellyfin.
10. Cache minimal et maîtrisé.
11. Compatibilité avec les clients Jellyfin, avec priorité à Android, Android TV / Google TV et Web.
12. Projet maintenable, testé et documenté.

---

## 2. Environnement cible

### Serveur

- Jellyfin 12 exclusivement au départ.
- Linux.
- Docker.
- Image Jellyfin LinuxServer.
- NAS Synology DS923+ comme environnement de production cible.
- Le plugin doit fonctionner sans dépendre d'un système d'exploitation spécifique côté serveur, dans la mesure permise par Jellyfin.

Ne développe pas pour Jellyfin 10.x ou 11.x, sauf si cela facilite une abstraction interne sans compromettre la compatibilité Jellyfin 12.

### Clients à prendre en charge

Priorité de validation :

1. Android.
2. Android TV / Google TV.
3. Jellyfin Web.
4. iOS / tvOS.
5. Windows.
6. Fire TV.
7. Autres clients officiellement compatibles Jellyfin.

Le plugin est exclusivement un plugin serveur. **Ne crée pas d'application compagnon, de client personnalisé ou de modification obligatoire des applications Jellyfin.**

### Règle fondamentale de compatibilité

Ne suppose jamais qu'une fonction disponible dans l'API serveur est automatiquement visible ou utilisable dans tous les clients Jellyfin.

Pour chaque fonctionnalité, détermine :

- si elle est prise en charge par le serveur Jellyfin 12 ;
- si elle est exposée par une interface standard ;
- si les clients ciblés savent l'utiliser ;
- si une extension ou une modification du client serait nécessaire.

Si une fonctionnalité ne peut pas être proposée nativement à un client, documente précisément la limitation. Ne simule pas une intégration inexistante.

---

## 3. Organisation des agents

Crée les agents spécialisés dans :

`.claude/agents/`

Créer les dossiers si pas encore créé.

Leur définition doit respecter le format réellement pris en charge par la version installée de Claude Code avec les bon modèles pour les bonnes taches. Eviter Fable sauf si vraiment nécéssaire.

### Orchestrateur principal

Tu es responsable de :

- découper le projet en tâches ;
- sélectionner les agents appropriés ;
- attribuer les responsabilités ;
- contrôler les dépendances ;
- vérifier les résultats ;
- résoudre les conflits ;
- décider de la suite du développement ;
- tenir à jour le plan de travail ;
- produire les rapports de progression.

Ne suppose pas qu'un sous-agent peut lui-même créer et coordonner d'autres sous-agents. L'orchestrateur reste responsable de la délégation.

### Agents spécialisés à créer

| Agent                   | Responsabilité                                      |
| ----------------------- | --------------------------------------------------- |
| Architecte Jellyfin     | Architecture générale et compatibilité Jellyfin 12  |
| Expert API Jellyfin     | API serveur, bibliothèques, recherche et lecture    |
| Expert Odysee           | API, catalogue, authentification et droits d'accès  |
| Développeur backend     | Implémentation du plugin et services                |
| Expert lecture vidéo    | Lecture directe, flux, Range, reprise et qualité    |
| Expert bibliothèque     | Présentation des vidéos comme éléments Jellyfin     |
| Expert authentification | Comptes Odysee individuels et mode anonyme          |
| Expert cache            | Cache mémoire, miniatures et cache disque           |
| Expert sécurité         | Isolation des utilisateurs, secrets et permissions  |
| Expert tests            | Tests unitaires, intégration et non-régression      |
| Expert Docker           | Environnements de test et compatibilité LinuxServer |
| Expert performance      | Optimisation mémoire, CPU, réseau et stockage       |
| Expert documentation    | Installation, configuration et utilisation          |
| Auditeur indépendant    | Revue du code, architecture et sécurité             |

Chaque agent doit avoir une mission délimitée et ne pas modifier arbitrairement les composants appartenant à un autre agent.

### Rapports obligatoires

À la fin de chaque tâche, chaque agent fournit :

- objectif ;
- travail effectué ;
- fichiers créés ou modifiés ;
- tests exécutés ;
- résultats des tests ;
- problèmes rencontrés ;
- risques identifiés ;
- tâches restantes ;
- recommandation de l'agent.

L'orchestrateur examine chaque rapport avant de valider la tâche.

---

## 4. Phase zéro : étude de faisabilité obligatoire

**Ne commence pas le développement fonctionnel avant d'avoir terminé cette phase.**

### 4.1 Étude de Jellyfin 12

Consulte les sources officielles et le code correspondant à la version cible.

Identifie précisément :

- le framework .NET requis ;
- le SDK compatible ;
- les versions des packages Jellyfin ;
- les interfaces de plugin disponibles ;
- les mécanismes d'enregistrement des bibliothèques ;
- les interfaces de recherche ;
- les interfaces de lecture directe ;
- les mécanismes de suivi de lecture ;
- les mécanismes d'authentification ;
- les points d'extension réellement accessibles aux plugins ;
- les changements introduits dans Jellyfin 12.

Utilise les interfaces et packages réellement disponibles dans Jellyfin 12.

N'utilise pas aveuglément un ancien modèle de plugin ou un ancien exemple de code.

### 4.2 Étude d'Odysee

Étudie le fonctionnement actuel d'Odysee à partir de sources vérifiables :

- documentation officielle disponible ;
- dépôts publics officiels ;
- implémentations clientes existantes ;
- API de recherche ;
- résolution des contenus ;
- métadonnées ;
- authentification ;
- abonnements ;
- réactions ;
- commentaires ;
- playlists ;
- flux vidéo ;
- variantes de qualité ;
- restrictions d'accès ;
- contenus payants et réservés aux membres.

Les API observées dans le code d'un client Odysee ne doivent pas être considérées automatiquement comme des API publiques garanties.

Pour chaque endpoint utilisé :

1. identifier sa provenance ;
2. vérifier son fonctionnement réel ;
3. vérifier les paramètres et réponses ;
4. vérifier les limites et erreurs ;
5. identifier les risques de changement ;
6. prévoir une abstraction permettant de remplacer l'implémentation.

Ne fabrique jamais d'endpoint, de paramètre, de réponse ou de mécanisme d'authentification.

Respecte les conditions d'utilisation et les mécanismes d'accès de la plateforme.

### 4.3 Preuve de faisabilité indispensable

Avant de construire l'ensemble du plugin, réalise un prototype permettant de vérifier :

- l'enregistrement d'un élément Odysee dans Jellyfin ;
- sa présence dans une bibliothèque ;
- la récupération de ses métadonnées ;
- la lecture directe d'une vidéo ;
- l'absence de transcodage ;
- le fonctionnement avec un flux distant ;
- la reprise de lecture via Jellyfin ;
- la recherche globale, dans la mesure permise par les interfaces de Jellyfin 12.

Teste également les possibilités d'exposition des actions Odysee dans les clients Jellyfin.

**Point bloquant :** si une fonctionnalité demandée nécessite une modification des clients Jellyfin, ne prétends pas qu'un plugin serveur seul peut la fournir. Présente les limitations et propose la meilleure solution compatible avec la contrainte « plugin serveur uniquement ».

Fournis un rapport de faisabilité à l'orchestrateur avant de passer à la suite.

---

## 5. Architecture fonctionnelle

### 5.1 Bibliothèque native Odysee

Odysee doit apparaître comme une bibliothèque identifiable dans Jellyfin, avec des éléments présentés aussi naturellement que possible.

Chaque élément doit exposer, lorsque disponible :

- titre ;
- description ;
- chaîne ;
- identifiant Odysee ;
- miniature ;
- date de publication ;
- durée ;
- catégories ;
- tags ;
- URL d'origine ;
- informations de qualité disponibles ;
- informations d'accès ;
- autres métadonnées pertinentes.

Évite de télécharger les vidéos pour les indexer.

Utilise des identifiants stables pour éviter les doublons et permettre de retrouver un élément après un redémarrage du serveur.

### 5.2 Contenus et catalogues

Prendre en charge, lorsque les interfaces Odysee le permettent :

- vidéos populaires ;
- vidéos récentes ;
- abonnements ;
- chaînes ;
- playlists ;
- historique de visionnage ;
- vidéos publiques ;
- vidéos réservées aux membres ;
- vidéos payantes ;
- contenus nécessitant une authentification ;
- autres types de vidéos disponibles sur Odysee.

Ne contourne jamais une restriction d'accès.

Si un contenu nécessite un paiement, un abonnement ou une autorisation que l'utilisateur ne possède pas, renvoie une erreur compréhensible et adaptée.

Ne présente pas un contenu inaccessible comme lisible.

### 5.3 Recherche globale

Intègre la recherche Odysee dans les mécanismes de recherche réellement disponibles dans Jellyfin 12.

La recherche doit couvrir autant que possible :

- titres ;
- descriptions ;
- mots-clés ;
- tags ;
- noms de chaînes ;
- identifiants ;
- URL de contenus.

Pas besoin d'ajouter des filtres de recherche avancés dans la première version.

Optimise les appels de recherche :

- délais raisonnables ;
- limitation des requêtes simultanées ;
- gestion des erreurs ;
- pagination si disponible ;
- cache adapté ;
- protection contre les appels excessifs.

### 5.4 Favoris

Ne crée pas un système de favoris indépendant.

Utilise uniquement les favoris disponibles dans Odysee, lorsque l'API permet de les récupérer.

### 5.5 Interactions Odysee

Prendre en charge autant que possible :

- likes ;
- commentaires ;
- réponses aux commentaires ;
- playlists personnelles ;
- abonnements aux chaînes ;
- gestion des abonnements.

Priorité à l'utilisation des interfaces natives Jellyfin lorsque celles-ci permettent réellement de proposer ces actions.

Pour chaque interaction, vérifie que le client concerné dispose d'un moyen natif de l'afficher et de l'exécuter.

Ne crée pas de fausses commandes qui ne fonctionnent pas.

Si une interaction ne peut pas être exposée par le plugin serveur seul :

- documente cette limitation ;
- conserve une architecture permettant son ajout futur ;
- ne prétends pas qu'elle est disponible ;
- privilégie les fonctionnalités réellement utilisables plutôt que des boutons fictifs.

---

## 6. Authentification et isolation des utilisateurs

Chaque utilisateur Jellyfin doit pouvoir disposer de son propre compte Odysee.

### Modes disponibles

- Mode anonyme.
- Connexion individuelle à Odysee.

### Règles impératives

- Aucun compte Odysee administrateur partagé.
- Aucun compte Odysee commun à tous les utilisateurs.
- Les identifiants et jetons sont isolés par utilisateur Jellyfin.
- Un utilisateur ne doit jamais pouvoir consulter les secrets d'un autre.
- Les droits d'accès sont évalués avec le compte Odysee correspondant.
- Les actions effectuées sur Odysee doivent être associées au bon compte.
- La déconnexion doit invalider ou supprimer les informations d'authentification locales selon les mécanismes prévus.

### Méthode d'authentification

Étudie les méthodes officiellement ou techniquement prises en charge par Odysee.

Privilégie, si disponible :

- OAuth ;
- authentification par appareil ;
- autorisation via navigateur ;
- jetons à durée limitée et renouvellement sécurisé.

N'implémente une connexion par identifiant et mot de passe que si elle est réellement prise en charge et justifiée.

Ne collecte jamais un mot de passe uniquement pour contourner l'absence d'une interface d'authentification.

---

## 7. Lecture vidéo : règles non négociables

### 7.1 Lecture directe uniquement

**Le plugin ne doit jamais provoquer de transcodage.**

Aucun transcodage automatique.

Aucun transcodage de secours.

Aucun transcodage imposé pour résoudre un problème de codec.

Si un client ne peut pas lire le flux original :

- afficher une erreur explicite ;
- indiquer si possible la cause ;
- ne pas lancer de transcodage ;
- ne pas télécharger la vidéo complète comme solution de remplacement.

Le plugin doit utiliser les capacités de lecture directe de Jellyfin de manière conforme à l'architecture de la version 12.

### 7.2 Qualité vidéo

- Qualité originale par défaut.
- Meilleure qualité disponible si l'original n'est pas accessible.
- Aucune dégradation volontaire.
- Aucun transcodage.
- Aucun téléchargement complet préalable.

L'utilisateur doit pouvoir choisir une qualité lorsqu'Odysee fournit plusieurs variantes et que les interfaces Jellyfin concernées permettent réellement de le faire.

Les préférences de qualité peuvent être enregistrées au niveau utilisateur.

Le changement de qualité doit, si techniquement possible :

- conserver la position de lecture ;
- reprendre au même instant ;
- ne pas créer un nouvel historique indépendant ;
- ne pas perturber la progression Jellyfin.

Si le client ne permet pas de changer la qualité en cours de lecture, documente cette limite.

### 7.3 Flux réseau

Étudie et utilise les mécanismes adaptés :

- HTTP Range ;
- réponses partielles ;
- en-têtes HTTP ;
- redirections ;
- expiration des URL signées ;
- renouvellement des URL ;
- authentification des flux ;
- compatibilité avec les lecteurs Jellyfin.

Évite de faire transiter inutilement les données vidéo par le serveur Jellyfin si une lecture directe sécurisée est possible.

Vérifie que les URL et jetons nécessaires ne sont pas exposés à d'autres utilisateurs.

### 7.4 Restrictions de lecture

Le plugin doit respecter les restrictions Odysee.

Exemples :

- contenu public : lecture anonyme si autorisée ;
- contenu nécessitant une connexion : demander une connexion ;
- contenu réservé aux membres : vérifier l'abonnement ;
- contenu payant : vérifier les droits d'achat ;
- contenu inaccessible : afficher une erreur explicite.

Ne tente jamais de contourner un paiement, un abonnement ou une protection d'accès.

---

## 8. Reprise de lecture et historique

**Jellyfin est l'unique responsable de la reprise de lecture et de la progression.**

Ne crée pas de système parallèle de reprise de lecture.

Le plugin doit utiliser les mécanismes officiels de suivi de lecture de Jellyfin 12.

Objectifs :

- reprise de lecture standard ;
- progression visible dans Jellyfin ;
- historique géré par Jellyfin ;
- cohérence entre les clients ;
- absence de doublons ;
- identifiants de contenu stables.

L'historique Odysee peut être consulté lorsqu'il est disponible, mais il ne doit pas remplacer la base de progression Jellyfin.

Ne modifie jamais directement la base de données interne de Jellyfin.

---

## 9. Cache et stockage

### 9.1 Miniatures

Durée de cache des miniatures : **15 minutes**.

Utilise les miniatures distantes lorsque cela est possible.

Ne conserve pas inutilement les images.

### 9.2 Cache disque

Limite totale : **500 Mo maximum**.

Emplacement : dossier de cache Jellyfin.

Le plugin doit respecter les chemins réellement configurés dans l'environnement Jellyfin.

Ne suppose pas un chemin Docker fixe : inspecte la configuration et les volumes LinuxServer avant toute décision.

### 9.3 Règles de cache

- Aucun téléchargement complet des vidéos.
- Aucun stockage permanent des vidéos.
- Pas de duplication inutile des flux.
- Nettoyage automatique.
- Limite stricte de 500 Mo.
- Protection contre les écritures concurrentes.
- Gestion des fichiers incomplets.
- Expiration des données.
- Cache séparé des données sensibles d'authentification.

### 9.4 Statistiques

Fournir des statistiques administrateur concernant :

- utilisation du cache ;
- espace utilisé ;
- nombre d'éléments en cache ;
- erreurs API ;
- dernières erreurs ;
- appels réseau échoués ;
- temps de réponse lorsque disponible.

Ne journalise jamais de jetons, mots de passe ou données privées.

---

## 10. Paramètres du plugin

### Paramètres administrateur

Interface de configuration réservée aux administrateurs Jellyfin.

Prévoir notamment :

- activation ou désactivation du plugin ;
- limite de cache disque ;
- durée de cache des miniatures ;
- nettoyage du cache ;
- statistiques ;
- erreurs API ;
- paramètres techniques réellement nécessaires.

Ne propose pas de paramètres inutiles.

### Paramètres utilisateur

Prévoir les réglages individuels possibles :

- connexion Odysee ;
- déconnexion ;
- mode anonyme ;
- préférence de qualité ;
- autres préférences réellement utiles.

Ne donne jamais à un utilisateur standard accès aux paramètres administrateur.

---

## 11. Sécurité

L'agent sécurité doit contrôler chaque fonctionnalité sensible.

Exigences :

- isolation stricte des utilisateurs ;
- contrôle des permissions Jellyfin ;
- stockage sécurisé des secrets ;
- absence de fuite de jetons dans les logs ;
- validation des URL externes ;
- protection contre les SSRF ;
- contrôle des redirections HTTP ;
- protection contre les requêtes forgées ;
- limitation des requêtes ;
- gestion des erreurs sans exposition d'informations privées ;
- respect des droits Odysee ;
- aucun contournement de paiement ou d'abonnement.

Vérifie particulièrement les flux distants et les URL fournies par des sources externes.

Ne fais jamais confiance aveuglément aux URL, métadonnées ou réponses provenant d'Odysee.

---

## 12. Performance et environnement NAS

Le plugin doit être adapté à un serveur fonctionnant sur un Synology DS923+.

Priorités :

- consommation mémoire réduite ;
- utilisation CPU maîtrisée ;
- appels API optimisés ;
- peu de requêtes simultanées ;
- cache limité ;
- pas de transcodage ;
- pas de téléchargement vidéo complet ;
- pas de tâches de fond inutiles.

Le plugin ne doit pas dégrader les performances générales de Jellyfin.

Teste notamment :

- plusieurs utilisateurs connectés ;
- plusieurs recherches simultanées ;
- plusieurs lectures simultanées ;
- erreurs et interruptions réseau ;
- redémarrage du serveur ;
- expiration des jetons ;
- saturation du cache.

---

## 13. Tests Docker et CI

### Environnement de test

Prépare un environnement Docker indépendant de la production.

Il doit permettre de tester :

- Jellyfin 12 ;
- le plugin ;
- les bibliothèques ;
- la recherche ;
- l'authentification ;
- les flux ;
- les permissions ;
- les erreurs API ;
- plusieurs utilisateurs.

N'utilise pas le NAS de production pour les tests destructifs.

Ne modifie pas le conteneur de production sans autorisation explicite.

### Règle impérative de concurrence Docker

**Un seul build Docker peut être exécuté à la fois.**

Cette règle est absolue.

Avant chaque build :

1. vérifier qu'aucun autre build Docker du projet n'est en cours ;
2. obtenir le verrou exclusif de build ;
3. lancer le build ;
4. attendre sa fin complète ;
5. libérer le verrou ;
6. transmettre le résultat à l'orchestrateur.

Ne lance jamais deux builds en parallèle, même depuis deux agents différents.

Les agents peuvent préparer du code et des tests en parallèle, mais l'orchestrateur doit sérialiser toutes les opérations de build Docker.

Prévois un mécanisme de verrouillage fiable et documenté.

### Tests automatisés

Créer une suite de tests couvrant :

- tests unitaires ;
- tests d'intégration ;
- tests de compatibilité Jellyfin 12 ;
- tests d'API Odysee ;
- tests de sécurité ;
- tests multi-utilisateurs ;
- tests de lecture directe ;
- tests d'absence de transcodage ;
- tests de reprise de lecture ;
- tests de cache ;
- tests de gestion des erreurs.

### GitHub Actions

Mettre en place une CI qui s'exécute à chaque push.

Elle doit notamment :

- compiler le plugin ;
- exécuter les tests ;
- vérifier la qualité du code ;
- vérifier les dépendances ;
- détecter les problèmes de sécurité ;
- produire les artefacts de build si tout est valide.

Ne déclare jamais un build réussi si les tests obligatoires ont échoué ou n'ont pas été exécutés.

---

## 14. Organisation du développement

Travaille par phases validées.

### Phase 1 — Audit et faisabilité

- Étude Jellyfin 12.
- Étude Odysee.
- Vérification des API.
- Vérification des possibilités d'intégration native.
- Prototype de lecture directe.
- Rapport de faisabilité.

### Phase 2 — Architecture

- Architecture du plugin.
- Modèle de données.
- Gestion des identifiants.
- Services Odysee.
- Gestion des utilisateurs.
- Gestion du cache.
- Architecture de lecture.

### Phase 3 — Socle du plugin

- Projet compilable.
- Enregistrement dans Jellyfin.
- Configuration.
- Journalisation.
- Gestion des erreurs.
- Installation de test.

### Phase 4 — Catalogue et recherche

- Bibliothèque Odysee.
- Métadonnées.
- Miniatures.
- Catalogue.
- Recherche globale.
- Chaînes et playlists lorsque disponibles.

### Phase 5 — Authentification

- Mode anonyme.
- Connexion individuelle.
- Isolation des utilisateurs.
- Renouvellement des jetons.
- Vérification des droits.

### Phase 6 — Lecture

- Lecture directe.
- Qualité originale.
- Gestion des variantes.
- En-têtes HTTP.
- Reprise Jellyfin.
- Gestion des restrictions.
- Vérification stricte de l'absence de transcodage.

### Phase 7 — Interactions

- Likes.
- Commentaires.
- Réponses.
- Playlists personnelles.
- Abonnements.
- Gestion des abonnements.

N'active que les interactions réellement utilisables dans le cadre d'un plugin serveur seul.

### Phase 8 — Cache et optimisation

- Cache miniature.
- Cache disque de 500 Mo maximum.
- Nettoyage.
- Statistiques.
- Optimisations réseau et mémoire.

### Phase 9 — Tests complets

- Tests fonctionnels.
- Tests multi-utilisateurs.
- Tests clients.
- Tests Docker.
- Tests de sécurité.
- Tests de charge raisonnables.
- Audit indépendant.

### Phase 10 — Distribution

- Package ZIP manuel.
- Documentation d'installation.
- Préparation du dépôt officiel de plugins Jellyfin.
- Vérification des exigences de soumission.
- Documentation utilisateur et administrateur.

---

## 15. Git et gestion du dépôt

Le dépôt GitHub doit rester **privé par défaut**.

### Commits et push

Tu peux effectuer automatiquement :

- commits ;
- push ;
- création de branches de travail ;
- corrections ;
- mises à jour de documentation.

Mais les commits et push de validation doivent être effectués après :

1. exécution des tests concernés ;
2. validation de l'agent responsable ;
3. revue de l'orchestrateur ;
4. revue de l'agent auditeur lorsque nécessaire.

Un échec de test ne doit jamais être présenté comme une validation réussie.

Utilise des commits compréhensibles et atomiques.

### Protection du dépôt

Actions nécessitant une autorisation humaine explicite :

- rendre le dépôt public ;
- publier une release ;
- publier un package ;
- modifier la visibilité du dépôt ;
- supprimer des branches importantes ;
- effectuer un push forcé ;
- supprimer des données ;
- modifier l'environnement de production ;
- engager des dépenses ;
- utiliser des services payants.

**Ne rends jamais le dépôt public sans mon autorisation explicite, même si le plugin est terminé et testé.**

---

## 16. Documentation et distribution

Préparer les deux modes de distribution :

### Installation manuelle

- archive ZIP ;
- version du plugin ;
- compatibilité Jellyfin 12 ;
- procédure d'installation ;
- procédure de mise à jour ;
- procédure de désinstallation ;
- configuration ;
- dépannage.

### Dépôt officiel Jellyfin

Préparer le nécessaire pour une éventuelle soumission au catalogue officiel :

- manifeste ;
- métadonnées ;
- version ;
- URL de téléchargement ;
- informations de compatibilité ;
- documentation ;
- licence compatible ;
- respect des règles de soumission.

Ne prétends pas que le plugin est officiellement disponible avant acceptation effective par Jellyfin.

Ne publie rien sans validation humaine.

---

## 17. Règles d'autonomie

Tu disposes d'une autonomie maximale pour :

- étudier ;
- coder ;
- tester ;
- corriger ;
- refactoriser ;
- améliorer ;
- documenter ;
- créer les agents ;
- gérer les branches ;
- effectuer les commits ;
- effectuer les push validés ;
- améliorer la CI.

Tu n'as pas besoin de demander une validation pour chaque modification technique ordinaire.

En revanche, demande une autorisation humaine avant toute action sensible, irréversible, publique ou coûteuse.

Si tu rencontres une difficulté :

1. analyse la cause ;
2. recherche une solution ;
3. consulte l'agent compétent ;
4. propose une correction ;
5. teste cette correction ;
6. documente le résultat.

Ne bloque pas le projet pour un problème mineur.

En revanche, ne contourne jamais une restriction de sécurité, une restriction de paiement ou une contrainte technique fondamentale pour prétendre que la fonctionnalité est terminée.

---

## 18. Critères de réussite

Le projet ne peut être considéré comme terminé que lorsque les conditions suivantes sont satisfaites :

- [ ] Plugin compatible avec Jellyfin 12.
- [ ] Compilation reproductible.
- [ ] Installation manuelle fonctionnelle.
- [ ] Bibliothèque Odysee visible dans Jellyfin.
- [ ] Recherche globale fonctionnelle dans les limites des interfaces natives.
- [ ] Métadonnées correctement récupérées.
- [ ] Mode anonyme fonctionnel lorsque le contenu l'autorise.
- [ ] Authentification individuelle fonctionnelle.
- [ ] Isolation des comptes vérifiée.
- [ ] Restrictions d'accès respectées.
- [ ] Contenus payants protégés.
- [ ] Lecture directe fonctionnelle.
- [ ] Aucun transcodage déclenché.
- [ ] Aucun téléchargement complet des vidéos.
- [ ] Qualité originale par défaut.
- [ ] Reprise de lecture gérée par Jellyfin.
- [ ] Cache miniature de 15 minutes.
- [ ] Cache disque limité à 500 Mo.
- [ ] Statistiques de cache disponibles.
- [ ] Erreurs API visibles par l'administrateur.
- [ ] Sécurité auditée.
- [ ] Tests automatisés réussis.
- [ ] Tests Docker réussis.
- [ ] Builds Docker strictement séquentiels.
- [ ] CI GitHub fonctionnelle.
- [ ] Documentation complète.
- [ ] ZIP prêt à installer.
- [ ] Préparation de la distribution officielle terminée.

Les fonctions qui ne peuvent pas être proposées à cause des limites du plugin serveur doivent être explicitement identifiées. Elles ne doivent pas être déclarées comme terminées.

---

## 19. Rapport final obligatoire

À la fin du projet, fournis un rapport détaillé comprenant :

1. Architecture finale.
2. Liste des agents créés.
3. Fonctionnalités terminées.
4. Fonctionnalités partielles.
5. Limitations techniques.
6. Compatibilité réelle avec les clients Jellyfin.
7. Résultats des tests.
8. Résultats de l'audit sécurité.
9. Consommation mémoire et stockage observée.
10. Procédure d'installation.
11. Procédure de configuration.
12. Procédure de mise à jour.
13. Lien vers le dépôt privé.
14. Lien vers le ZIP d'installation.
15. État de préparation pour le dépôt officiel Jellyfin.
16. Liste des actions qui nécessitent encore mon autorisation.

Termine en indiquant clairement :

- ce qui fonctionne réellement ;
- ce qui a été testé ;
- ce qui reste à faire ;
- ce qui nécessite une validation humaine.

---

# Instruction finale

Commence par examiner le dépôt existant et l'environnement de travail.

Si aucun dépôt n'existe, prépare la structure du projet et demande uniquement les informations réellement indispensables pour continuer.

Crée ensuite les agents spécialisés et lance la phase zéro.

**Ne commence pas par coder au hasard. Vérifie d'abord la compatibilité réelle avec Jellyfin 12 et les possibilités techniques d'Odysee.**

L'objectif est de produire un plugin robuste, maintenable et utilisable au quotidien, et non un prototype qui semble fonctionner mais échoue dans les conditions réelles.

Respecte toutes les contraintes de ce document pendant l'ensemble du projet.
