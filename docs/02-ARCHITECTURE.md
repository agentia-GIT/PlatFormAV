# Architecture — PlatFormAV

C# / .NET 8. Trois projets :

| Projet | Rôle |
|---|---|
| `src/PlatFormAV.Core` (net8.0, sans NuGet) | Tout le moteur : modèle, édition, sonde, export, matériel, performance, réglages, mises à jour, outils complémentaires |
| `src/PlatFormAV.App` (WPF, win-x64, exe unique) | Interface. Seule dépendance NuGet : `SharpCompress 0.38.0` (extraction `.7z` de FFMS2) |
| `tests/PlatFormAV.Tests` | Harnais console avec un **vrai FFmpeg** (41 tests) |

## Core
| Dossier | Contenu |
|---|---|
| `Models/Models.cs` | `Project`, `Track`, `Clip`, `MediaSource`, `StreamInfo` (dont `FieldOrder`, `MasteringDisplay`, `MaxCll`, `IsInterlaced`, `IsHdr`) |
| `Editing/TimelineEditor.cs` | Ajout, coupe, déplacement, rognage, suppression (ripple), durée = vitesse, pistes, annuler/rétablir |
| `Media/FfTools.cs` | Localise ffmpeg/ffprobe/ffplay (`codec`, dossier choisi, PATH) ; version ; `HasSoxr` ; `ProcessRunner` |
| `Media/MediaProbe.cs` | Sonde ffprobe JSON, durée des sous-titres texte, lecture HDR (première image), `EnrichAsync` (anciens projets), `KeyframeIndex` |
| `Export/ExportPlanner.cs` | Transforme le projet en `ExportPlan` (étapes FFmpeg) : sans recompression (segments + assemblage) ou x265 (graphe `filter_complex`) |
| `Export/AudioConvert.cs` | Upmix/downmix, rééchantillonnage (soxr ou swr), vitesse (`atempo` chaîné) |
| `Export/ExportRunner.cs`, `LoudnessAnalyzer.cs`, `SubtitleExport.cs` | Exécution et progression, mesure LUFS, sous-titres |
| `Hardware/Hardware.cs` | Processeur, RAM, GPU ; test réel des encodeurs matériels |
| `Perf/*` | Proxys (`ProxyBuilder`, `ProxyQueue`), cache d'images, index d'images clés, `PerfAdvisor` |
| `Settings/AppSettings.cs` | Réglages utilisateur (`settings.json`) |
| `Update/UpdateService.cs` | Releases GitHub (application + FFmpeg), `ByTagAsync`, `PickAsset`, SHA-256 |
| `Tools/*` | FFMS2 (P/Invoke), OCR Tesseract, installateur des outils portables |

## Chaîne d'export x265 (`ExportPlanner.Build`)
1. Vidéo : pour chaque clip → `[désentrelacement bwdif] → setpts → fps → scale (Lanczos) → pad → setsar → format 10 bits` ; trous = `color` noir ; pistes superposées = `overlay`. Le résultat de chaque piste est concaténé.
2. Audio : par clip `AudioConvert.AddChain` (canaux, rééchantillonnage, gain, limiteur) puis `concat`. Les pistes non modifiées sont copiées.
3. Débit cible = max des débits sources × facteur (relevé si agrandissement, exposant 0,75). Passe 1 et passe 2 si x265 CPU en mode débit ; la passe 1 envoie l'audio filtré vers `pcm_s16le` / null.
4. Paramètres x265 : `aq-mode=3`, `rc-lookahead`, HDR10 explicite (`master-display`, `max-cll`, `hdr10-opt`, `repeat-headers`).
5. Couleur : `-colorspace`, `-color_primaries`, `-color_trc` recopiés de la source ; `-tag:v hvc1` en MP4.

## Aperçu
`PreviewGrabber` (App) : image par instant via proxy, FFMS2 (index prêt) ou FFmpeg ; cache d'images ; repli automatique en cas d'échec.

## Interface (WPF)
`MainWindow` (barre de menus `TopMenu`, chutier, timeline `TimelineControl`, moniteurs `PreviewStage`, inspecteur), `ExportWindow`, `SettingsWindow`, `PerfPanel`, thème sombre `Theme.xaml` (gabarit global `MenuItem`/`ContextMenu`).

## Pièges connus
- Le WPF ne se compile pas dans l'environnement de développement Linux : **l'intégration continue (windows-latest) est la seule compilation de l'App**.
- Dans `Theme.xaml`, ancrer les remplacements sur le bon `ControlTemplate` (le premier motif trouvé peut appartenir à `ComboBoxItem`).
- Fond et premier plan explicites sur Windows ; `FormattableString.Invariant` pour les nombres.
- `x:Name` unique (les boutons Annuler/Rétablir de la barre de transport existent déjà).
- Options FFmpeg supprimées en 9.x : `-vsync` → `-fps_mode`.
