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
    expressions = 1.0         strength of the avatar's expression blend shapes (smile,
                              angry, sad, surprised), following the game's own faces
                              (0 or "off" disables them)
    blink = 1.0               strength of blinking and closed eyes (0 or "off" disables it)
    texture_size = 2048       largest texture size (use 1024 to save memory)

  Physics (multipliers: 0.5 = half, 2 = double):
    skirt_weight = 1          how strongly skirts are pulled down
    skirt_stiffness = 1       how strongly skirts spring back to their shape
    hair_weight = 0.3         default 0.3: light, like the game's own hair
    hair_stiffness = 0        default 0: hair swings freely
    bust_weight = 1
    bust_stiffness = 1
    bust_range = 15           furthest the chest may swing, in degrees (lower it if
                              clothes warp when she moves quickly)
    other_weight = 1          other swinging parts: ribbons, hoods...
    other_stiffness = 1
    collision_size = 1        size of every physics collision. The model's own VRM
                              colliders are recreated as they are; parts they leave
                              uncovered (hips, legs under a skirt) get fitted ones.
                              Raise it if a skirt passes through the body.
    skirt_flare = 0           degrees the skirt's resting shape is turned outward,
                              e.g. 15 for a fuller skirt

Changes take effect at the next game start. Only the value after "=" counts: the
descriptions next to it may be copied along, they are ignored. VRoidDiva.log lists
the settings it used and any line it could not understand.


Module image
------------
Put a PNG with the same name as the model next to it (MyAvatar.png next to
MyAvatar.vrm): it becomes the module's picture on the module select screen.
Any size works; it is scaled to fit without cropping (transparent margins fill
the rest). VRoidDiva.log shows the exact size the game uses on a line starting
with "Module images:".


Material settings (per texture)
-------------------------------
The first conversion also writes MyAvatar.materials.txt next to MyAvatar.vrm, with
one section per texture of the model. Gloss, sharpness and opacity start out matching
the model's own materials (delete the file to have it written again), for example:

    [Body_00_CLOTH]
    shader = auto        auto, skin, cloth, hair or item
    gloss = 0.1          shiny highlight: 0 = matte, 1 = very shiny
    sharpness = 0.5      0 = wide, soft highlight; 1 = small, sharp highlight
    brightness = 1       1 = unchanged, 0.8 = darker, 1.2 = lighter

Edit the values with Notepad, save, and start the game: the avatar is converted
again. Delete a section (or the file) to go back to the defaults.


If something goes wrong
-----------------------
The file VRoidDiva.log in the mod folder (one level up) explains what happened
during the last game start.


Texture folders (random textures)
---------------------------------
The first time a model is converted, a folder with the model's name is created next
to it (MyAvatar\ next to MyAvatar.vrm), holding one folder per texture with the
model's own texture inside. Put more pictures (PNG or JPG) into a texture's folder:
versions of the avatar are built with the different pictures (every combination, or 6
random ones when there are more), and each time the game loads the avatar (a song, the
module screen) one is picked at random. Performers wearing the same module at the same
moment share the version, because the game loads it once for them all. A .txt with the same name as a picture (Hair_00_pink.txt next
to Hair_00_pink.png) gives that picture its own material settings, using the same
lines as MyAvatar.materials.txt, e.g. "gloss = 0.4" or "opacity = 0.8".

In MyAvatar.materials.txt (and those .txt files), two settings control transparency:
    transparency = auto       auto, opaque, cutout or blend
    opacity = 1               1 = solid, 0.5 = half see-through
"auto" draws blended parts (eyebrows, lashes...) as cutouts and keeps blending only for
mostly see-through textures such as glasses lenses.
