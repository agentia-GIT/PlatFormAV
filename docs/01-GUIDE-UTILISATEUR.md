# Guide utilisateur — PlatFormAV

PlatFormAV est une table de montage vidéo / audio multi-pistes pour Windows. Un seul `PlatFormAV.exe` ; FFmpeg est placé dans le dossier `codec` situé à côté.

## 1. Installation
1. Télécharger `PlatFormAV-win-x64.zip` sur la page *Releases* du dépôt https://github.com/agentia-GIT/PlatFormAV et extraire `PlatFormAV.exe`.
2. Au premier lancement, si FFmpeg est absent, l'application propose de le télécharger dans `codec\` (builds BtbN, somme SHA-256 vérifiée). On peut aussi y copier `ffmpeg.exe`, `ffprobe.exe` et `ffplay.exe`.
3. Mises à jour : *Paramètres › Mises à jour (application, FFmpeg)*.

## 2. Barre de menus
| Menu | Contenu |
|---|---|
| **Fichier** | Importer des médias (`Ctrl+I`), Ouvrir un projet (`Ctrl+O`), Enregistrer (`Ctrl+S`), Exporter (`Ctrl+E`) |
| **Édition** | Annuler (`Ctrl+Z`), Rétablir (`Ctrl+Y`), Couper à la tête de lecture (`S`), Supprimer (`Suppr`), Supprimer + combler (`Maj+Suppr`), Lier / délier, Gain audio |
| **Pistes** | Ajouter une piste vidéo, audio ou de sous-titres |
| **Projet** | Réglages (cadence, zone de travail), Performance (proxys, mémoire, cache), Optimisation automatique |
| **Paramètres** | Paramètres généraux (matériel, export), mises à jour, outils complémentaires (FFMS2, Tesseract) |

## 3. Monter
1. **Importer** : chaque fichier va dans le chutier. En le glissant sur la table de montage (ou double-clic), une fenêtre propose les pistes vidéo, audio et sous-titres à placer. Les clips d'un même fichier sont **liés**.
2. **Couper** (`S`), **déplacer** (aimantation aux autres clips et aux images clés), **rogner** les bords, **supprimer** avec ou sans fermeture du vide.
3. **Durée = vitesse** : changer la durée d'un clip dans l'inspecteur (« Durée / position… ») règle la vitesse (ralenti / accéléré) de la vidéo et de l'audio liés, de ×0,1 à ×10.
4. **Pistes** : V1 et A1 sont protégées ; les autres se suppriment. Les sous-titres forment les pistes S1, S2…
5. **Aperçu** : un moniteur par piste vidéo ; le bouton **Original** affiche la pleine définition.

## 4. Exporter
`Fichier › Exporter…` propose deux modes.

### Sans recompression
Les flux sont copiés (`-c copy`) puis remuxés en MKV ou MP4. Une vidéo ne se coupe sans recompression que sur ses images clés : chaque borne recule sur l'image clé précédente, de la même façon pour tous les clips (l'audio lié suit). Pas de trou dans une piste ; les segments d'une même piste doivent avoir les mêmes paramètres, sinon utiliser l'export x265.

### Recompression HEVC (x265)
- Encodeur : x265 CPU (défaut), NVENC, AMF, Quick Sync. Preset `slow`, 10 bits, **2 passes**.
- **Débit** : mode « source » = débit de la **source la plus riche** de la timeline × facteur (1,10 par défaut) ; relevé si la sortie est plus grande que la source. Mode CRF (14 par défaut) si le débit est inconnu.
- **Dimensions** : celles de la plus grande vidéo, ou imposées (homothétie conservée, bandes noires, Lanczos).
- **Qualité automatique** (depuis la 1.5.0) : sources entrelacées désentrelacées (bwdif) ; métadonnées HDR10 recopiées ; rééchantillonnage audio soxr.
- **Audio** : les pistes non modifiées sont copiées. Sinon : AC-3 (640 kb/s en 5.1), E-AC-3, AAC ou FLAC. Disposition auto / mono / stéréo / 5.1 / 7.1 : vrai **upmix** (centre voix renforcé, LFE 20–120 Hz, surround décorrélés) ou **downmix** pondéré. Option d'égalisation du volume (EBU R128) entre les passages.
- **Sous-titres** : texte fusionné en SRT (MKV) ou mov_text (MP4) ; image (PGS, VobSub) copiés tels quels en MKV.

Le bouton de vérification affiche la commande, les notes et les avertissements avant de lancer l'encodage.

## 5. Gros projets
`Projet › Performance` : proxys 360p compacts (créés en arrière-plan, dossier au choix), cache d'images, aperçus simultanés, décodage matériel avec repli, index d'images clés sur disque. L'export utilise toujours les originaux. `Optimisation automatique` mesure le projet et la machine et propose les réglages.

## 6. Outils complémentaires (dossier `codec`)
- **FFMS2** : décodage à accès direct (index `.ffindex` conservé) pour l'aperçu des originaux sans proxy.
- **Tesseract** : clic droit sur un média › *Sous-titres image → texte (OCR)…* crée un SRT ajouté au chutier. Langues par défaut : `fra,eng`.

## 7. Fichiers de l'application
- Projet : `*.pfav` (JSON). Réglages : `%APPDATA%\PlatFormAV\settings.json`. Proxys : `%LOCALAPPDATA%\PlatFormAV\proxies`.
- Les réglages d'un utilisateur existant gardent leurs anciennes valeurs (preset, passes, facteur, encodeur) ; seuls les nouveaux profils reçoivent les nouveaux défauts.
