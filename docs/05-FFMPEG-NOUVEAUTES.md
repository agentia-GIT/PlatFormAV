# Veille FFmpeg et choix de qualité (état au 2026-12-28)

## Versions
- **FFmpeg 9.1 « Gauss »** publiée le **2026-11-20** (branche créée le 2026-10-24). 9.0 : été 2026 (environ trois mois avant la 9.1) ; 8.0 : 2025-08-22.
- Build de référence de l'application : **BtbN/FFmpeg-Builds** (GPL complet). Le build `n9.1-63` testé contient : libx265, libsoxr, libzimg, libplacebo, libvmaf, libopus.
- Versions 6.1.1 (Ubuntu local) et 8.0.1 (distribution de la CI) utilisées en parallèle : les tests passent avec elles et avec la 9.1.

## Nouveautés 9.1 examinées
| Nouveauté | Décision |
|---|---|
| Encodeur AAC natif « extensivement amélioré » (options `aac_coder` nmr par défaut, `aac_rc`, `aac_nmr_speed`, `aac_ms`, `aac_is`, `aac_pns`, `aac_tns`) | Défauts 9.1 déjà optimaux : aucune option forcée. AAC 320/512/768 kb/s conservé. |
| Filtre `fruc_vulkan` (interpolation par flux optique NVIDIA, conversion de cadence) | Non retenu : dépend de Vulkan, absent des builds « essentials » ; la conversion de cadence reste `fps` |
| Encodeur APV Vulkan, ASTC, DSD, xHE-AAC (libfdk-xhe-aac absent des builds Windows) | Hors périmètre |
| Décodage DVD-Audio LPCM, H.264 data partitioning | Bénéfice automatique à l'import |
| Options supprimées en 9.x (`-vsync`) | **Corrigé** : l'OCR utilise `-fps_mode vfr` |

## Améliorations de qualité intégrées en 1.5.0 (mesurées)
| Sujet | Avant | Maintenant | Mesure (FFmpeg 9.1) |
|---|---|---|---|
| Sources entrelacées | Encodées telles quelles en progressif (effet peigne) | `bwdif` (`send_frame` ou `send_field` selon la cadence de sortie), seulement sur les images signalées entrelacées | idet : 100 / 100 images progressives après traitement, 0 entrelacée |
| HDR10 | Avertissement « métadonnées non recopiées » | `master-display`, `max-cll`, `repeat-headers`, `hdr10-opt` écrits dans x265 ; lus sur la 1ʳᵉ image avec `ffprobe -show_frames` | Sortie identique à la source (G/B/R/WP/L et MaxCLL/MaxFALL), une seule SEI, PQ et BT.2020 conservés |
| Rééchantillonnage audio | swr `filter_size=64:cutoff=0.97:phase_shift=15` | `soxr` précision 28 si le build l'inclut, sinon swr | Tonalité 23 kHz → 44,1 kHz : −79,5 dB (soxr) contre −72,1 dB (swr réglé) et −47,0 dB (swr par défaut) |
| Compatibilité 9.x | `-vsync` (supprimé) | `-fps_mode` | OCR : test passé avec 9.1 |

Les durées/encodages de ces essais utilisent des sources synthétiques : les gains **visuels** sur vos contenus réels ne sont pas chiffrés ici.

## Choix conservés
- **x265 CPU, preset slow, 10 bits, 2 passes** (débit = source la plus riche × 1,10) : meilleur rapport qualité/poids que NVENC.
- **`aq-mode=3`** : meilleure répartition dans les zones sombres en 10 bits.
- **FLAC / AC-3 640 k** pour l'audio recompressé selon le conteneur (MKV : FLAC ; MP4 : AAC).
- **Dolby Vision** : la couche DV n'est pas conservée par un ré-encodage ; non géré.
- **Pas de réglage x265 supplémentaire** (psy-rd, bframes, sao…) : aucune mesure sur contenu réel ne le justifie ; à étudier avec VMAF sur vos sources.

## Pistes non réalisées
- Mesure VMAF / SSIM après export (libvmaf présent dans le build BtbN) pour afficher un score de qualité.
- Métadonnées AC-3 (`dialnorm`, `dmix_mode`, niveaux de mixage) à partir du loudness mesuré.
- Conversion de cadence par interpolation (`fruc_vulkan`) pour les NVIDIA compatibles.
- Détection automatique du télécinéma (`fieldmatch`, `decimate`) pour les sources 3:2 pulldown.

## Sources
- https://phoronix.com/news/FFmpeg-9.1-Released (liste « version 9.1 »)
- https://www.free-codecs.com/news/ffmpeg-9-1-is-out-better-aac-audio-new-formats-and-how-to-update-on-windows.htm (différences de builds Windows)
- https://github.com/BtbN/FFmpeg-Builds/releases (builds et `checksums.sha256`)
