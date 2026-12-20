# VRoidDiva

A mod for **Hatsune Miku: Project DIVA Mega Mix+** (Steam) that adds your VRoid avatars
(`.vrm`) to the game as modules. Drop a `.vrm` file into a folder, start the game, and pick
your avatar on the module select screen. It dances to every song with the game's own
motions, its hair and clothes swing with physics, and its mouth moves with the lyrics.

## Install

1. Install [DIVA Mod Loader](https://github.com/blueskythlikesclouds/DivaModLoader/releases)
   if you haven't yet (a mod manager such as DIVA Mod Manager does this for you).
2. Download **[release/VRoidDiva.zip](release/VRoidDiva.zip)** and extract it into the game's
   `mods` folder, so you get `…\Hatsune Miku Project DIVA Mega Mix Plus\mods\VRoidDiva\`.
   (In Steam: right-click the game → *Manage* → *Browse local files* to find the game folder.)
3. Copy your `.vrm` files into `mods\VRoidDiva\avatars\`.
4. Start the game. The first start after adding or changing a model converts it; a small
   "Converting VRoid avatars…" window appears while that happens. Later starts are instant.
5. Choose the new module on **Hatsune Miku's** module select screen. The module is named
   after the file (`Sakura.vrm` → "Sakura").

That's all: no command prompt, no extra tools. To remove an avatar, delete its `.vrm` and
start the game again.

### Optional per-avatar settings

Put a text file with the same name next to the model (`Sakura.txt` next to `Sakura.vrm`):

```
name = Sakura (Summer)   # module name shown in the game
character = RIN          # MIKU (default), RIN, LEN, LUKA, NERU, HAKU, KAITO, MEIKO, SAKINE, TETO
lip_sync = 1.0           # mouth opening strength; 0 or off disables lip sync
texture_size = 2048      # largest texture size; 1024 saves memory
```

## What it does

Everything is read from **your own** game installation at conversion time: the stock
character's skeleton, its module and item tables, and its hair physics settings. No game
data is included in the mod.

- **Animations with the avatar's own proportions.** Every VRM humanoid bone becomes a
  helper node that copies the *rotation* of the matching game bone, while staying at the
  avatar's *own* joint position. A long-legged or short avatar keeps its own build; it just
  moves the way Miku moves. Fingers, eyes and twist helpers are mapped too, where the game
  has an equivalent bone.
- **Automatic height.** The avatar is scaled so its head is at the same height as the
  character's, and turned to face the same way (VRM 0.x models face backwards in their file).
- **Physics.** VRoid spring bones (hair, skirt, ribbons, accessories) become the game's own
  physics chains ("osage"). Stiffness and drag come from the avatar's spring settings,
  layered over the character's stock hair parameters, and the avatar's spring colliders
  become physics collisions, so hair stays out of the head and body.
- **Lip sync from the avatar's own blend shapes.** The game drives lip sync by opening
  the character's jaw. The mod adds a jaw to the avatar that follows the game's jaw. How
  much each vertex of the face follows it is solved from the avatar's own **"A" mouth blend
  shape**, including the hinge point, so the mouth opens the way the avatar's VRoid
  mouth does.
- **Materials and textures.** Base color textures (with transparency for hair tips,
  eyelashes and similar) are converted to the game's compressed texture format.

The module replaces the whole default costume, so none of Miku's own body shows through.

## Known limitations

- **Not yet confirmed in the running game.** This project was built and tested outside the
  game: the tests convert real VRoid and VRM 1.0 sample avatars and check that the output
  files read back correctly. They also simulate how the game evaluates bones and physics
  chains, and check that the avatar sits exactly in its rest pose, that bones follow the
  game's rotations around the avatar's own joints, and that physics chains start at the
  right places. The simulation follows the game's documented node types, but it has not
  been checked frame by frame against the real game. If something looks wrong in game,
  please open an issue and attach `mods\VRoidDiva\VRoidDiva.log`.
- **Mouth shapes.** The game's lip sync is jaw-driven, so the avatar's mouth opens and
  closes but does not form distinct "I/U/E/O" shapes. Blinking and facial expressions
  (smile, angry…) are not converted, because the game drives these with face bones that
  VRoid avatars don't have.
- **Shading.** VRoid's MToon toon shading (outlines, shade color, rim light) is replaced
  by the game's standard cloth and skin shaders using the avatar's base color textures.
- **Feet.** Each joint follows the game's rotations at the avatar's own lengths, so an
  avatar with much shorter or longer legs than the character may float slightly or dip into
  the floor in crouching poses.
- **Module select picture.** New modules have no thumbnail image on the select screen.
- Module IDs 8000–8399 are used. If another mod uses the same IDs, one of them will not appear.

## For developers

The mod has two parts:

- `src/VRoidDivaLoader/loader.c` builds `VRoidDiva.dll`, which DIVA Mod Loader loads.
  Its `Init` runs the converter before the game reads its databases.
- `src/VRoidDiva.Converter` is the C# converter (`VRoidDivaConverter.exe`, self-contained),
  built on [MikuMikuLibrary](https://github.com/blueskythlikesclouds/MikuMikuLibrary), which
  is included as a git submodule. It writes DIVA Mod Loader `mod_` databases (object and
  texture databases, item and module tables, `lang2/mod_str_array.toml`) plus the object set
  and osage skin parameters, and caches each avatar in `cache/` so it only converts once.

```sh
git clone --recurse-submodules https://github.com/CSTestCS/VRoidDiva
dotnet test tests/VRoidDiva.Tests          # set VROIDDIVA_SAMPLES to a folder of .vrm files
build/package.sh                           # needs x86_64-w64-mingw32-gcc; writes release/VRoidDiva.zip
```

Third-party licenses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
