# Brouillon de message à Odysee

À envoyer par l'humain (pas par un agent). Canaux possibles : formulaire d'aide d'Odysee (`help@odysee.com`
ou le support accessible depuis odysee.com), ou le serveur Discord officiel. Version anglaise ci-dessous,
suivie d'une traduction française pour relecture.

---

**Subject:** Third-party Jellyfin plugin — OIDC client registration and playback path confirmation

Hello Odysee team,

I am developing an open-source, non-commercial server plugin that lets people browse and watch free Odysee
videos from their own self-hosted Jellyfin media server (https://jellyfin.org). The plugin never downloads
full videos, never re-encodes them, never bypasses paid or members-only restrictions, and keeps request rates low.
The repository is currently private: github.com/garnajee/jellyfin-plugin-odysee (I can give you access on request).

I have two questions:

1. **Sign-in for individual users.** I would like each Jellyfin user to sign in with their own Odysee account,
   without the plugin ever handling their password. Your SSO (`sso.odysee.com`, realm `Users`) advertises the
   OAuth 2.0 Device Authorization Grant, which fits a TV/media-server setting well (the user enters a code on
   `odysee.com/$/activate`). Could you register a public OIDC client for this plugin (device flow,
   `offline_access`, audience `odysee-apis`), or tell me the recommended way for third-party clients to
   authenticate users?

2. **Playback path.** Direct `player.odycdn.com` stream URLs are (understandably) restricted for server-side
   clients. The only path I found that works without imitating your web app is the public RSS media enclosure
   (`odysee.com/$/rss/media/{name}/{claim_id}/{sd_hash_prefix}.mp4`), resolved only when a user actually presses
   play, for free content only. Is this acceptable to you for this use case? If not, is there an approved way
   for a third-party client to obtain playable stream URLs for free videos?

I'm happy to follow any usage guidelines, rate limits, or a specific User-Agent you'd like me to send.

Thank you for your time,
Garnajee

---

**Traduction (relecture)**

Objet : Plugin Jellyfin tiers — enregistrement d'un client OIDC et confirmation de la voie de lecture

Bonjour,

Je développe un plugin serveur libre et non commercial qui permet de parcourir et regarder les vidéos gratuites
d'Odysee depuis un serveur multimédia Jellyfin auto-hébergé. Le plugin ne télécharge jamais de vidéo complète,
ne ré-encode rien, ne contourne aucune restriction payante ou réservée aux membres, et limite le nombre de requêtes.

1. **Connexion individuelle** : pouvez-vous enregistrer un client OIDC public pour ce plugin (device flow,
   `offline_access`, audience `odysee-apis`), ou m'indiquer la méthode recommandée pour les clients tiers ?
2. **Voie de lecture** : la seule voie fonctionnelle sans imiter votre application web est la pièce jointe RSS
   publique, résolue uniquement au moment de la lecture et pour les contenus gratuits. Est-ce acceptable ?
   Sinon, existe-t-il une voie approuvée ?

Je respecterai volontiers vos règles d'usage, limites de débit ou User-Agent spécifique.
