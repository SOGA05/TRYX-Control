# TRYX Control

Application Windows légère pour piloter l'écran du watercooling **TRYX PANORAMA 240**, sans le logiciel d'origine (KANALI).

> **Projet non officiel**, sans lien avec TRYX. Testé sur un seul écran : PANORAMA 240 (USB `391A:1011`), firmware 2.0.6, Windows 11. À utiliser à tes risques.
>
> *Unofficial Windows controller for the TRYX PANORAMA 240 AIO display. Tested on one unit only.*

![La fenêtre de TRYX Control](docs/images/fenetre.png)

## Ce qu'elle fait

- Envoyer ses propres images, GIF et vidéos, avec un aperçu du cadrage exact
- Choisir un fond déjà enregistré sur l'écran
- Régler la luminosité, éteindre ou rallumer l'écran
- Afficher jusqu'à trois infos : processeur, carte graphique et sa température (NVIDIA), mémoire, date et heure
- Rétablir les réglages trouvés à la première connexion
- Démarrer avec Windows et rester près de l'horloge

<img src="docs/images/panneau.png" width="300" alt="Le panneau près de l'horloge">

## Installation

Il faut Windows 10 ou 11 (64 bits) et le [SDK .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet publish src/TryxControl.App -c Release -o dist -p:PublishReadyToRun=true
```

Pour envoyer ses propres fonds, il faut aussi **ffmpeg** avec libx264, qui n'est pas fourni ici : télécharge une version Windows depuis [ffmpeg.org](https://ffmpeg.org/download.html), puis place `ffmpeg.exe` (et ses DLL, s'il y en a) dans `dist\ffmpeg\`. Sinon, l'application utilise celui de KANALI s'il est installé.

Ferme KANALI avant de lancer `dist\TryxControl.exe` : un seul programme peut parler à l'écran à la fois.

## Sécurité

- Aucun pilote à installer : l'application passe par celui de Windows (`usbprint.sys`).
- Aucune commande de mise à jour du firmware n'existe dans le code.
- Chaque réglage est relu sur l'écran après l'envoi. Un fond existant n'est jamais remplacé.

## Limites connues

- L'application ne sait pas supprimer un fond de l'écran.
- La température du processeur n'est pas proposée : elle demande un pilote noyau.
- Pas de notifications Windows ou Discord.
- L'écran de test s'est parfois déconnecté en boucle, y compris avec KANALI. La cause est inconnue ; l'application espace alors ses essais.
- Le défilement de plusieurs fonds n'est pas proposé : il peut figer l'écran avec le firmware 2.0.6.

## Développement

```powershell
dotnet test
```

- `src/TryxControl.App` : l'interface (WPF)
- `src/TryxControl.Core` : le protocole et la session USB
- `src/TryxControl.Cli` : `tryxctl`, en ligne de commande
- `src/TryxControl.Probe` : l'outil de diagnostic en lecture seule

Les détails sont dans [docs/application.md](docs/application.md) et [docs/stage1-probe.md](docs/stage1-probe.md).

## Remerciements

Le protocole de l'écran a été documenté par le projet [DXVSI/Tryx-Linux-GUI](https://github.com/DXVSI/Tryx-Linux-GUI) (licence MIT). Le code de TRYX Control est écrit séparément.

TRYX, PANORAMA et KANALI sont des marques de leurs propriétaires.

## Licence

[MIT](LICENSE)
