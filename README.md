# PlatFormAV

Table de montage **vidéo / audio multi-pistes** pour Windows, pensée pour travailler **sans recompression** des sources, avec une sortie **HEVC (x265)** optimisée quand un ré-encodage est nécessaire.

## Fonctions

- **Multi-pistes, tous formats** : tout ce que FFmpeg sait lire (MKV, MP4, MOV, TS, AVI, WAV, FLAC, AC-3, DTS, TrueHD…). Chaque fichier importé crée un clip vidéo + un clip par piste audio, **liés** entre eux.
- **Couper, déplacer, rogner, supprimer** : coupe à la tête de lecture (`S`), suppression simple ou avec fermeture du vide (`Suppr` / `Maj+Suppr`), déplacement à la souris avec aimantation, rognage des bords, annuler/rétablir illimité, ajout de pistes.
- **Images clés** visibles sur les clips vidéo ; les coupes s'y aimantent (bouton *Images clés*), navigation image clé précédente / suivante (`Ctrl+←` / `Ctrl+→`).
- **Export « sans recompression »** : les flux sont copiés tels quels (`-c copy`) puis remuxés en **MKV** ou **MP4**. Les segments sont extraits avec une coupe précise à l'image clé près, puis assemblés.
- **Export HEVC / x265** (par défaut : x265 CPU, preset slow, 10 bits, 2 passes, débit = source la plus riche × 1,10, audio filtré compris) : timeline complète (pistes vidéo superposées, trous noirs, gain audio, décalages), **10 bits**, débit **égal ou supérieur à la source** (débit de la source la plus riche × facteur, 1,10 par défaut) ou CRF, 1 ou 2 passes, encodeurs **x265 (CPU)**, **NVENC**, **AMF**, **Quick Sync**. Les pistes audio non modifiées sont copiées sans recompression.
- **Gros projets fluides** (*Projet › Performance*, enregistré dans le fichier projet) : **proxys 360p compacts** (juste visionnables, quelques % du poids de l'original ; modes compact, léger ou image par image), créés en arrière-plan (NVENC, repli x264) dans un dossier au choix — changer, rediriger ou transférer vers un autre disque —, cache d'images en mémoire, nombre d'aperçus simultanés, décodage matériel avec repli automatique, index d'images clés conservé sur disque, annulation compressée. Le bouton **Original** affiche l'image en pleine définition. L'**optimisation automatique** mesure le projet et la machine puis propose les réglages (avant/après). L'export utilise toujours les fichiers d'origine.
- **Sous-titres** : le chutier affiche les pistes de sous-titres de chaque média. En glissant un média sur la table de montage (ou double-clic), une fenêtre propose les pistes vidéo, audio et sous-titres à placer. Les sous-titres forment des pistes **S1, S2…** gérées comme les autres (couper, déplacer, rogner, vitesse, muet, supprimer) et s'affichent dans l'aperçu. Export : texte fusionné en SRT (MKV) ou mov_text (MP4) ; sous-titres image (PGS, VobSub) copiés tels quels sur une piste à un seul clip, en MKV.
- **Outils complémentaires portables** (dossier `codec`, installables et mis à jour depuis *Paramètres › Outils complémentaires*) : **FFMS2** (décodeur à accès direct avec index conservé sur disque : l'aperçu des originaux sans proxy est nettement plus rapide ; FFmpeg reprend la main tant que l'index n'est pas prêt ou en cas d'échec) et **Tesseract** (OCR : clic droit sur un média › *Sous-titres image → texte (OCR)* transforme PGS/VobSub/DVB en fichier SRT ajouté au chutier, utilisable ensuite comme n'importe quelle piste S). Dépôt manuel possible : `codec\ffms2\ffms2.dll` et `codec\tesseract\tesseract.exe` + `tessdata\`. Tesseract est extrait de l'installateur UB Mannheim (avec 7-Zip s'il est présent, sinon installation silencieuse dans `codec\tesseract` avec l'autorisation Windows) ; les langues viennent de `tessdata_fast`.
- **Qualité de conversion** (export x265) : sources **entrelacées** désentrelacées par **bwdif** ; **métadonnées HDR10** (mastering display, MaxCLL/MaxFALL) recopiées dans le flux x265 ; **rééchantillonnage audio soxr** (précision 28 bits) quand le build FFmpeg l'inclut ; upmix/downmix audio réels (voir `docs/05-FFMPEG-NOUVEAUTES.md`).
- **⚙ Paramètres** : détection du processeur, de la mémoire et des cartes graphiques (test réel des encodeurs matériels), **optimisation automatique** (profils Qualité / Équilibré / Vitesse : threads, preset, décodage matériel, files d'attente selon la RAM, lookahead, priorité), valeurs d'export par défaut.
- **Mises à jour** depuis les *Releases* de ce dépôt (somme SHA-256 vérifiée) et mise à jour de **FFmpeg** (builds BtbN, SHA-256 vérifié).

## Installation

1. Télécharger `PlatFormAV-win-x64.zip` depuis la page *Releases* (ou l'artefact d'une exécution *Actions*) et extraire `PlatFormAV.exe`.
2. Au premier lancement, si FFmpeg est absent, l'application propose de le télécharger dans le dossier `codec` situé à côté de l'exe. Vous pouvez aussi y copier vous-même `ffmpeg.exe`, `ffprobe.exe` (et `ffplay.exe` pour la lecture).

## Raccourcis

| Action | Raccourci |
|---|---|
| Importer / Ouvrir / Enregistrer / Exporter | `Ctrl+I` / `Ctrl+O` / `Ctrl+S` / `Ctrl+E` |
| Couper (clips sélectionnés, sinon toutes les pistes) | `S` |
| Supprimer / supprimer + combler | `Suppr` / `Maj+Suppr` |
| Annuler / Rétablir | `Ctrl+Z` / `Ctrl+Y` |
| Image précédente / suivante (10 images avec `Maj`) | `←` / `→` |
| Image clé précédente / suivante | `Ctrl+←` / `Ctrl+→` |
| Début / fin, lecture (ffplay) | `Début` / `Fin`, `Espace` |
| Zoom (ou `Ctrl`+molette) | `+` / `-` |

## À savoir sur la coupe sans recompression

- Une vidéo ne se coupe sans recompression **que sur ses images clés**. Chaque borne de coupe **recule sur l'image clé précédente**, de façon identique pour tous les clips : deux morceaux contigus restent contigus. L'audio lié suit exactement la vidéo.
- Les GOP *ouverts* (certains Blu-ray) peuvent faire perdre quelques images en fin de segment.
- Dans ce mode, une piste ne peut pas contenir de **trou** (ils sont refermés, avec avertissement) et **les segments d'une même piste doivent avoir les mêmes paramètres** (codec, résolution, fréquence d'échantillonnage). Sinon, utiliser l'export x265.
- Les segments sont extraits dans le dossier temporaire (réglable) avant l'assemblage final : prévoir l'espace libre correspondant.

## Mises à jour (pour le mainteneur)

L'application interroge `https://api.github.com/repos/agentia-GIT/PlatFormAV/releases/latest` et attend dans la release :

- `PlatFormAV-win-x64.zip` (contient `PlatFormAV.exe`) ;
- `PlatFormAV-win-x64.zip.sha256` (somme de contrôle, **obligatoire**, sinon la mise à jour est refusée).

Le workflow `.github/workflows/build.yml` produit ces deux fichiers :

- à chaque *push* : compilation + tests + artefact téléchargeable dans *Actions* ;
- pour publier une version : lancer le workflow **Build** à la main (*Run workflow*) en renseignant `version` (ex. `1.0.1`), ou pousser un tag `v1.0.1`. La release GitHub est créée automatiquement.

## Compiler

```powershell
dotnet publish src/PlatFormAV.App/PlatFormAV.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Tests du moteur (nécessitent FFmpeg dans le `PATH`) : `dotnet run --project tests/PlatFormAV.Tests`.

## Documentation

| Fichier | Contenu |
|---|---|
| `docs/01-GUIDE-UTILISATEUR.md` | Utilisation pas à pas |
| `docs/02-ARCHITECTURE.md` | Modules, flux de données, choix techniques |
| `docs/03-PUBLICATION.md` | Compiler, tester, publier une version |
| `docs/04-DEPANNAGE.md` | Erreurs connues et solutions |
| `docs/05-FFMPEG-NOUVEAUTES.md` | Veille FFmpeg et choix de qualité |
| `prompts/PROMPT_PROJET_INSTRUCTIONS.md` | Instructions permanentes du projet |
| `prompts/PROMPT_FINAL_PLATFORMAV.md` | Prompt de reprise du projet (à coller dans une nouvelle conversation) |
| `CHANGELOG.md` | Historique des versions |

## Structure

- `src/PlatFormAV.Core` : modèle de projet, éditeur de timeline, sonde ffprobe, index d'images clés, planificateur et exécuteur d'export, détection du matériel, réglages, mises à jour.
- `src/PlatFormAV.App` : interface WPF (timeline, aperçu, export, paramètres).
- `tests/PlatFormAV.Tests` : tests avec un vrai FFmpeg (coupes, assemblages, x265, MP4, annulation…).
