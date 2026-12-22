# Étape 1 — Probe (lecture seule)

Commandes (depuis la racine du dépôt) :

    dotnet build -c Release
    src\TryxControl.Probe\bin\Release\net8.0-windows\TryxControl.Probe.exe list
    src\TryxControl.Probe\bin\Release\net8.0-windows\TryxControl.Probe.exe dry-run
    src\TryxControl.Probe\bin\Release\net8.0-windows\TryxControl.Probe.exe run [--close-kanali] [--timeout 3000] [--verbose]

Garanties :
- Pilote inchangé : `usbprint.sys`, interface `GUID_DEVINTERFACE_USBPRINT`, CreateFile/ReadFile/WriteFile uniquement (aucun IOCTL).
- Le schéma `Protos/tryx_wire_probe.proto` ne déclare que les requêtes 100, 101 et 102 (vérifié par un test unitaire).
- Refus de démarrer si KANALI, UDB.exe, Screen.exe, TryxMiddleware.exe ou un outil de flash tourne
  (comportement inchangé sans `--close-kanali`).
- Ouverture exclusive (share mode 0) + mutex `Global\TryxControl.UsbDeviceOwner`.
- Lecture bulk IN asynchrone toujours en attente, réarmée immédiatement (20→200 ms après une lecture vide).
- Arrêt immédiat sur : réponse inattendue, octets hors trame, erreur protobuf, erreur Win32, écriture partielle, timeout.
- Ctrl+C : annulation des I/O en cours, fermeture du handle, vérification que le périphérique est toujours présent.
- Journal `logs/probe-<date>.log` (hex de chaque chunk USB et de chaque trame) + rapport `logs/probe-<date>.json`.

Trames envoyées (vérifiées par tests) :

    DeviceInformationQuery    54 52 59 58 0B 00 00 00 0A 02 08 01 A2 06 04 0A 02 4E 41
    SystemConfigurationQuery  54 52 59 58 0B 00 00 00 0A 02 08 01 B2 06 04 0A 02 4E 41
    DeviceAuthenticationQuery 54 52 59 58 09 00 00 00 0A 02 08 01 AA 06 02 08 01

## Option `--close-kanali`

`run --close-kanali` ferme KANALI avant le test :

1. Détection et affichage (PID, état) de `KANALI.exe`, `Screen.exe`, `TryxMiddleware.exe`, `UDB.exe`
   et des outils de flash (`usb_dl`, `fwupdate`, `rkdeveloptool`, `upgrade_tool`).
2. **Outil de flash détecté : abandon immédiat, aucun processus n'est touché** (interrompre un flash
   peut rendre l'écran inutilisable).
3. Fermeture propre : `CloseMainWindow()` sur les processus qui ont une fenêtre (KANALI principal) ;
   les processus sans fenêtre (UDB, Screen…) doivent s'arrêter avec KANALI. Attente jusqu'à 5 s.
4. S'il reste des processus : affichage de la liste, puis confirmation explicite (taper `OUI`) avant
   tout `Kill()`. Toute autre réponse, ou une console non interactive, vaut refus → abandon.
5. Nouvelle recherche : si un processus est encore (ou de nouveau) actif → abandon.

Ensuite viennent les mêmes vérifications qu'avant, dans cet ordre, avec arrêt immédiat en cas d'échec :

| Garde | Vérification | Code de sortie |
|---|---|---|
| 0 | `--close-kanali` réussi | 6 (2 si outil de flash) |
| 1 | aucun processus KANALI / pont / flash actif | 2 |
| 2 | exactement un RK PANO présent | 3 |
| 3 | verrou TRYX Control libre | 2 |
| 4 | ouverture exclusive du handle, avant tout transfert | 5 |

Limite connue : sur ce PC, KANALI tourne avec des privilèges plus élevés que le terminal
(son chemin d'exécutable n'est pas lisible). Windows bloque alors `CloseMainWindow()` et `Kill()`
depuis un terminal non administrateur : Probe l'indique et abandonne. Solutions : lancer Probe dans
un terminal administrateur, ou quitter KANALI depuis son icône de la zone de notification.

Codes de sortie de l'étape USB : 0 succès, 4 réponse inattendue, 5 erreur USB, 130 Ctrl+C.

## Correctifs du 2026-12-16 (après les deux premiers essais)

1. **Fermeture de KANALI** : `IsRunning()` s'appuie sur la même liste de processus que la détection
   et compare les PID. Un processus en cours de terminaison reste « actif » ; après `Kill()`, Probe
   attend jusqu'à 5 s sa disparition réelle. La vérification finale distingue un PID qui n'a pas fini
   de se terminer d'un processus relancé sous un nouveau PID.
2. **Lecture bulk IN** : un indicateur explicite remplace `Thread.ThreadState` (un thread d'arrière-plan
   non démarré vaut `Background | Unstarted`, ce qui faussait le test). `StartReceiving()` attend que le
   premier `ReadFile` soit réellement en attente dans le pilote, sinon arrêt. `Write()` refuse d'envoyer
   quoi que ce soit tant qu'aucune lecture n'est armée.
3. **Fermeture du transport** : `Dispose()` ne lève jamais d'exception ; l'erreur d'origine est
   journalisée avant la fermeture du handle.
4. **Traçabilité** : chaque réponse est associée au `track_id` de sa requête (0 pour les trois requêtes
   d'amorçage, imposé par le protocole) ; une différence arrête le test. Les trames reçues avant toute
   requête et celles restées non traitées au moment d'un arrêt sont journalisées en hexadécimal et
   ajoutées au rapport JSON, qui est écrit même en cas d'arrêt (`StopReason`).

Tests du transport réel sans USB : un tube nommé Windows en mode asynchrone joue le rôle de l'écran,
ouvert avec les mêmes appels `CreateFile` / `ReadFile` / `WriteFile`. Couverts : lecture armée avant
envoi, lectures partielles, délai dépassé, Ctrl+C, disparition du périphérique, `track_id` différent,
réponse inattendue, trame reçue avant toute requête, fermeture sans lecteur démarré.
