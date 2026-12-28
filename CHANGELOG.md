# Historique des versions

Format : version — date — changements. Les versions 1.0.1 à 1.0.6 (corrections de compilation et d'interface du 2026-12-09 au 2026-12-10) sont regroupées.

## 1.5.0 — 2026-12-28 — Qualité de conversion (FFmpeg 9.1)
- **Désentrelacement** : une source entrelacée (`field_order` tt/bb/tb/bt) est désentrelacée par `bwdif` avant l'encodage (`send_frame` si la cadence de sortie est celle de la source, sinon `send_field` puis `fps`). Mesure : 100 images sur 100 deviennent progressives. Les images non signalées entrelacées ne sont pas touchées.
- **HDR10** : mastering display et MaxCLL/MaxFALL sont lus (première image) puis écrits explicitement dans x265 (`master-display`, `max-cll`, `repeat-headers`, `hdr10-opt`), même quand le graphe de filtres perd les métadonnées (incrustation, anciens FFmpeg). L'ancien avertissement « métadonnées non recopiées » disparaît avec x265.
- **Audio** : rééchantillonnage `soxr` (précision 28) si le build FFmpeg contient libsoxr, repli sur le filtre swr long sinon. Rejet de l'aliasing mesuré : −79,5 dB contre −72 dB (23 kHz → 44,1 kHz).
- **Compatibilité FFmpeg 9.x** : l'OCR utilisait `-vsync`, supprimé dans FFmpeg 9 ; remplacé par `-fps_mode vfr` (l'OCR échouait avec « Unrecognized option 'vsync' » sur un FFmpeg 9.1).
- Les projets enregistrés avant la 1.5.0 sont complétés automatiquement au premier export x265 (ordre des trames, HDR).
- Tests : 3 nouveaux tests (désentrelacement, HDR10, soxr) ; la suite passe avec FFmpeg 6.1.1, 8.0.1 et 9.1. L'intégration continue exécute les tests avec les deux.
- Documentation réorganisée : `docs/`, `CHANGELOG.md` (les prompts et instructions restent en local, hors Git).
- Menu du chutier : « Créer le proxy » (le libellé indiquait encore 540p).

## 1.4.3 — 2026-12-16
- Vraie barre de menus : **Fichier, Édition, Pistes, Projet, Paramètres**, chaque clic déroule ses options (raccourcis affichés). Remplace le bouton « ☰ Menu » et la barre de boutons de la 1.4.2.
- Style des menus : déclencheur `Role` limité au modèle `MenuItem`.

## 1.4.2 — 2026-12-16
- Barre de boutons à côté du menu (abandonnée en 1.4.3 à la demande de l'utilisateur).

## 1.4.1 — 2026-12-15
- Correction de l'erreur « La valeur du paramètre doit être comprise entre 0 et 3579139… (paragraphWidth) » : clips très larges en zoom fort.

## 1.4.0 — 2026-12-15
- **Proxys** : 360p « compacts » (GOP 15, qualité réduite, `-tune fastdecode`) ; modes compact, léger, image par image ; l'aperçu utilise la hauteur du proxy.
- **Export x265 qualité optimale par défaut** : preset `slow`, 10 bits, 2 passes, débit = source la plus riche × 1,10, `aq-mode=3`, CRF 14 en mode qualité constante.
- Débit vidéo estimé quand le flux ne le déclare pas (MKV, TS) : débit du conteneur moins l'audio.
- Correction de la passe 1 (« Filter concat:out:a0 has an unconnected output ») quand l'audio est filtré.

## 1.3.1 — 2026-12-11
- Installation de Tesseract : fichier temporaire unique et délai d'attente de l'installateur (erreur « fichier utilisé par un autre processus »).
- Mise à jour de FFmpeg : recherche de l'archive par le tag `latest` et nom d'archive variable (BtbN).

## 1.3.0 — 2026-12-11
- **OCR Tesseract** (sous-titres image PGS/VobSub/DVB → SRT) et **décodeur FFMS2** portables dans `codec`, installation et mise à jour depuis *Paramètres › Outils complémentaires*.

## 1.2.0 — 2026-12-11
- **Pistes de sous-titres** (S1, S2…) gérées comme les autres pistes ; import vers le chutier ; choix des pistes vidéo, audio et sous-titres au placement.

## 1.1.0 — 2026-12-11
- Proxys, aperçu rapide et réglages de performance du projet ; égalisation du volume (EBU R128) entre les passages audio ; info-bulles ; durée = vitesse ; inspecteur de clip ; barre de raccourcis de la timeline.

## 1.0.x — 2026-12-09 → 2026-12-10
- 1.0.0 : table de montage multi-pistes, export sans recompression et x265, mises à jour.
- Interface inspirée de Surround Studio ; export avec dimensions imposées ; vraie conversion mono/stéréo → 5.1/7.1 ; retour écran multipiste ; gestion des médias (supprimer, relier) ; suppression de pistes (sauf V1/A1).
