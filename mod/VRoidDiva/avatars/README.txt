VRoidDiva - put your VRoid avatars here
=======================================

1. Export your model from VRoid Studio as a .vrm file (VRM 0.x or VRM 1.0 both work).
2. Copy the .vrm file into this folder.
3. Start the game. The first start after adding or changing a model converts it
   (a small "Converting VRoid avatars..." window is shown; this can take a minute).
4. Pick the new module on Hatsune Miku's module select screen.

The module is named after the file (MyAvatar.vrm -> "MyAvatar").
To remove an avatar, delete its .vrm file and start the game again.


Optional settings
-----------------
Create a text file with the same name as the model, e.g. MyAvatar.txt next to
MyAvatar.vrm, containing any of these lines:

    name = My Avatar          the module name shown in the game
    character = MIKU          which character the module belongs to:
                              MIKU, RIN, LEN, LUKA, NERU, HAKU, KAITO, MEIKO, SAKINE, TETO
    lip_sync = 1.0            strength of the avatar's mouth blend shapes during songs
                              (0 or "off" disables lip sync, 0.5 = half, 2 = double)
    texture_size = 2048       largest texture size (use 1024 to save memory)

Changes take effect at the next game start.


If something goes wrong
-----------------------
The file VRoidDiva.log in the mod folder (one level up) explains what happened
during the last game start.
