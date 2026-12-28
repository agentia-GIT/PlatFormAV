# Dépannage — PlatFormAV

| Symptôme | Cause | Solution |
|---|---|---|
| « FFmpeg introuvable » | `ffmpeg.exe` / `ffprobe.exe` absents | Accepter le téléchargement au démarrage, ou copier les exe dans `codec\` à côté de `PlatFormAV.exe` |
| Mise à jour FFmpeg : « archive introuvable dans la release BtbN » | Nom d'archive changé (corrigé en 1.3.1) | Mettre l'application à jour (≥ 1.3.1) |
| Installation de Tesseract : « le fichier est utilisé par un autre processus » | Ancien installateur resté actif (corrigé en 1.3.1 : nom unique + délai de 5 min) | Fermer `tesseract-ocr-…exe` dans le Gestionnaire des tâches puis réessayer ; ou déposer `codec\tesseract\tesseract.exe` + `tessdata\` à la main |
| OCR : « Unrecognized option 'vsync' » | FFmpeg 9 a supprimé `-vsync` (corrigé en 1.5.0) | Mettre l'application à jour (≥ 1.5.0) |
| « La valeur du paramètre doit être comprise entre 0 et 3579139… (paragraphWidth) » | Clip très large en zoom fort (corrigé en 1.4.1) | Mettre à jour (≥ 1.4.1) |
| Export : « Filter concat:out:a0 has an unconnected output » | Passe 1 avec audio filtré (corrigé en 1.4.0) | Mettre à jour (≥ 1.4.0) |
| Image entrelacée (« peigne ») dans l'export x265 | Version < 1.5.0 | Mettre à jour ; le désentrelacement bwdif est automatique. Un projet ancien est complété au premier export |
| HDR terne ou métadonnées absentes après export | Encodage matériel (NVENC…) ou version < 1.5.0 | Utiliser x265 (CPU) ; les métadonnées HDR10 ne sont garanties qu'avec lui |
| Rééchantillonnage audio moins fin | Build FFmpeg sans libsoxr | Utiliser le build BtbN (*Paramètres › Mises à jour*) ; sinon repli sur le filtre swr long |
| Export sans recompression : une coupe « recule » | La vidéo ne se coupe que sur les images clés | Comportement normal ; avertissement affiché. Utiliser l'export x265 pour une coupe à l'image |
| « Segments incompatibles » en export sans recompression | Codec / résolution / fréquence différents dans une même piste | Utiliser l'export x265 |
| Aperçu lent sur de gros fichiers | Pas de proxy, index FFMS2 en cours | *Projet › Performance* : créer les proxys, ou installer FFMS2 |
| L'encodeur NVENC / AMF / QSV est refusé | Pilote trop ancien ou GPU absent | L'application bascule sur x265 (CPU) avec avertissement ; mettre à jour le pilote |
| Réglages d'export anciens | `settings.json` conserve les valeurs d'avant | *Paramètres* › Optimisation automatique, ou supprimer `%APPDATA%\PlatFormAV\settings.json` |

## Journal
- Export : la fenêtre affiche la commande, les notes (désentrelacement, débit de référence, HDR) et les avertissements.
- Les fichiers temporaires sont dans le dossier choisi dans *Paramètres* (par défaut le dossier temporaire Windows).

## Signaler un problème
Ouvrir une *issue* sur https://github.com/agentia-GIT/PlatFormAV avec : version (⚙ dans la barre), version de FFmpeg (*Paramètres › Mises à jour*), capture de l'erreur, et la commande affichée à l'export.
