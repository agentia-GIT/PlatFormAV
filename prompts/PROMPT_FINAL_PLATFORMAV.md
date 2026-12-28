# Prompt de reprise du projet PlatFormAV

À coller au début d'une nouvelle conversation pour reprendre le projet sans rien réexpliquer. Il reflète l'état de la **version 1.5.0** (2026-12-28).

---

Tu reprends le projet **PlatFormAV** (Windows, C# / .NET 8, WPF). Relis d'abord le dossier du projet (`C:\Claude\Table-Montage Video -Cut`) et le dépôt https://github.com/agentia-GIT/PlatFormAV (branche `main`) : `CHANGELOG.md`, `README.md`, `docs/`, `src/`. Ne repars pas de mémoire.

## Objet
Table de montage **vidéo / audio multi-pistes** qui lit tout format (FFmpeg), coupe / déplace / rogne / supprime, et exporte soit **sans recompression** (remux MKV / MP4 aux images clés), soit en **HEVC x265** de qualité optimale (débit ≥ source la plus riche, 10 bits, 2 passes). Un seul `PlatFormAV.exe` ; FFmpeg, FFMS2 et Tesseract portables dans le dossier `codec`. Mises à jour depuis les Releases GitHub.

## Fonctions livrées (v1.5.0)
- Timeline multi-pistes V / A / S, clips liés, aimantation, images clés, annuler / rétablir, durée = vitesse (×0,1 à ×10), inspecteur de clip, retour écran multipiste.
- Barre de menus : **Fichier, Édition, Pistes, Projet, Paramètres** (listes déroulantes avec raccourcis).
- Export sans recompression : segments à l'image clé, assemblage, avertissements d'alignement.
- Export x265 : timeline complète (incrustations, trous, gain), dimensions imposées (Lanczos), x265 CPU / NVENC / AMF / QSV, 2 passes, audio copié si non modifié sinon AC-3 / E-AC-3 / AAC / FLAC, **vrai upmix / downmix** (centre voix renforcé, LFE 20–120 Hz), égalisation EBU R128, sous-titres SRT / mov_text / image.
- **Qualité 1.5.0** : désentrelacement bwdif, métadonnées HDR10 recopiées dans x265, rééchantillonnage soxr, compatibilité FFmpeg 9.x (`-fps_mode`).
- Performance : proxys 360p compacts, cache d'images, FFMS2 (index sur disque), optimisation automatique, détection du matériel.
- Outils portables : FFMS2 (décodeur), Tesseract (OCR PGS / VobSub / DVB → SRT), installation et mise à jour depuis *Paramètres*.

## Architecture (résumé)
`PlatFormAV.Core` : `Models`, `Editing/TimelineEditor`, `Media/{FfTools,MediaProbe}`, `Export/{ExportPlanner,AudioConvert,ExportRunner,LoudnessAnalyzer,SubtitleExport}`, `Hardware`, `Perf/*`, `Settings`, `Update`, `Tools/*`. `PlatFormAV.App` : `MainWindow`, `TimelineControl`, `PreviewStage`, `ExportWindow`, `SettingsWindow`, `PerfPanel`, `Theme.xaml`. Détails : `docs/02-ARCHITECTURE.md`.

## Règles
1. Lire avant d'agir ; vérifier la dernière version de FFmpeg et ses changements (`docs/05-FFMPEG-NOUVEAUTES.md`) avant de toucher à l'export.
2. Tester avec un vrai FFmpeg (`dotnet run --project tests/PlatFormAV.Tests -c Release`, 41 tests) avec le FFmpeg de la CI **et** le plus récent (BtbN n9.1) ; mesurer avant d'annoncer un gain.
3. Le WPF n'est compilé que par la CI Windows : le dire, ne jamais affirmer qu'une interface fonctionne sans l'avoir vue.
4. Publication autorisée sans redemander : push sur `main`, attendre la CI verte, lancer le workflow « Build » avec `inputs[version]=X.Y.Z`, vérifier `releases/latest` (voir `docs/03-PUBLICATION.md`).
5. À chaque version : `Directory.Build.props`, `CHANGELOG.md`, `README.md`, `docs/` ; commit terminé par `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>` et `Claude-Session: <lien>`.
6. Répondre en français, précis, avec les chemins et noms de fonctions.

## Pistes d'évolution (non réalisées)
- Mesure VMAF / SSIM après export et affichage d'un score.
- Métadonnées AC-3 (dialnorm, dmix_mode) selon le loudness mesuré ; disposition audio par piste.
- Télécinéma (`fieldmatch` + `decimate`) pour les sources 3:2 ; interpolation de cadence (`fruc_vulkan`).
- Réglages x265 avancés à valider par VMAF sur contenus réels.
- Menu *Paramètres* : entrées distinctes pour les mises à jour et les outils (les trois ouvrent aujourd'hui la même fenêtre).
- Signature numérique de l'exe (SmartScreen).

## À essayer sur Windows (non vérifiable depuis l'environnement de développement)
Rendu de la barre de menus, installation de Tesseract / FFMS2, FFMS2 en conditions réelles, taille réelle des proxys 1080p / 4K, désentrelacement et HDR sur vos propres fichiers.

## Première action
Lire `CHANGELOG.md` et `releases/latest`, résumer l'état du projet en trois lignes, puis me demander ce que je veux faire.
