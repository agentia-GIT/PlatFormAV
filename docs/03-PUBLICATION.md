# Publication — PlatFormAV

Dépôt : https://github.com/agentia-GIT/PlatFormAV (branche `main`). Les `.exe` ne sont jamais commités : ils sont produits par GitHub Actions.

## 1. Environnement de développement
- Linux : `dotnet build src/PlatFormAV.Core` et `tests/PlatFormAV.Tests` fonctionnent ; le projet WPF (`PlatFormAV.App`) ne se compile **que** sous Windows → c'est l'intégration continue qui le vérifie.
- Tests : `dotnet run --project tests/PlatFormAV.Tests -c Release` (FFmpeg et ffprobe dans le `PATH`). Pour tester un autre FFmpeg, le placer en tête du `PATH` : `PATH=/chemin/ffmpeg/bin:$PATH dotnet run …`.
- Le harnais affiche la version de FFmpeg utilisée (`ffmpeg : …`). Dernier résultat : **41 réussis, 0 échoué** avec FFmpeg 6.1.1 (Ubuntu, local) et n9.1 (BtbN) ; en CI : FFmpeg 8.0.1 (distribution, 39 réussis et 2 ignorés) puis n9.1.

## 2. Intégration continue (`.github/workflows/build.yml`)
| Travail | Contenu |
|---|---|
| `tests` (ubuntu-latest) | installe FFmpeg (apt, 8.0.1 sur ubuntu-latest) puis FFmpeg n9.1 BtbN (somme SHA-256 vérifiée), lance les tests avec chacun |
| `windows` (windows-latest) | `dotnet publish` exe unique (self-contained, win-x64, compressé), zip + somme SHA-256, artefact, release GitHub si version |

Déclencheurs : *push* sur `main`, tag `v*`, *pull request*, lancement manuel (`workflow_dispatch`, champ `version`).

## 3. Publier une version
1. Mettre à jour `Directory.Build.props` (`Version`), `CHANGELOG.md`, `README.md`, `docs/`.
2. Commiter, puis pousser : `git push origin HEAD:main`.
3. Attendre que le *push* passe au vert (compilation de l'App).
4. Lancer le workflow : `gh api -X POST repos/agentia-GIT/PlatFormAV/actions/workflows/build.yml/dispatches -f ref=main -f 'inputs[version]=X.Y.Z'`.
5. Vérifier : `gh api repos/agentia-GIT/PlatFormAV/releases/latest --jq .tag_name` doit renvoyer `vX.Y.Z`.

La release contient `PlatFormAV-win-x64.zip` et `PlatFormAV-win-x64.zip.sha256` (**obligatoire** : sans somme, l'application refuse la mise à jour).

## 4. Convention de commit
Message court, en français, préfixé par la version (`v1.5.0 : …`), terminé par deux lignes :
```
Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>
Claude-Session: https://claude.ai/code/session_01EjjiHYexSRBRPSZm7hoDrM
```

## 5. Diagnostic d'un échec de CI
`gh api repos/agentia-GIT/PlatFormAV/actions/runs?per_page=1 --jq '.workflow_runs[0]|[.status,.conclusion]|join(",")'`, puis les journaux du travail : `gh api repos/agentia-GIT/PlatFormAV/actions/jobs/<id>/logs | grep -iE "error"`.

## 6. Mises à jour côté utilisateur
- Application : `releases/latest` + somme SHA-256 du zip.
- FFmpeg : dernière release `BtbN/FFmpeg-Builds` (tag `latest`), archive `ffmpeg-*-win64-gpl.zip`, somme dans `checksums.sha256`.
- FFMS2 : release `FFMS/ffms2` (archive msvc `.7z`). Tesseract : page de l'UB Mannheim ; langues depuis `tessdata_fast`.
