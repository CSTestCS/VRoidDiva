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
lip_sync = 1.0           # strength of the mouth blend shapes; 0 or off disables lip sync
expressions = 1.0        # strength of the smile/angry/sad/surprised blend shapes; 0 or off disables them
blink = 1.0              # strength of blinking and closed eyes; 0 or off disables it
texture_size = 2048      # largest texture size; 1024 saves memory

# physics (multipliers: 0.5 = half, 2 = double)
skirt_weight = 1         # how strongly skirts are pulled down
skirt_stiffness = 1      # how strongly skirts spring back to their shape
hair_weight = 0.3        # default 0.3: light, like the game's own hair
hair_stiffness = 0       # default 0: hair swings freely
bust_weight = 1
bust_stiffness = 1
bust_range = 15          # furthest the chest may swing, in degrees
other_weight = 1         # other swinging parts: ribbons, hoods...
other_stiffness = 1
collision_size = 1       # size of every physics collision (the VRM's own colliders, recreated)
skirt_flare = 0          # degrees the skirt's resting shape is turned outward (e.g. 15)
```

### Module image

Put a PNG with the same name next to the model (`Sakura.png` next to `Sakura.vrm`) and it
becomes the module's picture on the module select screen. Any size works: it is scaled to
fit the game's module image without cropping or stretching (transparent margins fill the
rest). The exact size the game uses is read from your own game files and written to
`VRoidDiva.log` (a line starting with `Module images:`); a PNG of that size, or a larger
one with the same shape, looks sharpest.

### Material settings (per texture)

The first time a model is converted, VRoidDiva writes `Sakura.materials.txt` next to it,
with one section per texture of the model. Its values start out matching the model's own
materials: gloss and sharpness from the shine VRoid gives a material (its matcap texture) or
from roughness and metalness, and opacity from the material's colour. Delete the file to have
it written again from the model:

```
[Body_00_CLOTH]
# used by: N00_001_01_Tops_01_CLOTH (auto shader: cloth)
shader = auto        # auto, skin, cloth, hair or item
gloss = 0.1          # shiny highlight strength: 0 = matte, 1 = very shiny
sharpness = 0.5      # 0 = wide, soft highlight; 1 = small, sharp highlight
brightness = 1       # 1 = texture colour unchanged, 0.8 = darker, 1.2 = lighter
```

Two more settings control transparency:

```
transparency = auto  # auto, opaque, cutout or blend
opacity = 1          # 1 = solid, 0.5 = half see-through (the whole material)
```

With `auto`, parts the model blends (eyebrows, lashes, hair...) are drawn as cutouts, which the
game handles reliably; blending is kept only for textures that are mostly see-through, such as
glasses lenses.

Edit the values, save the file and start the game: the avatar is converted again. Delete
a section, or the whole file, to go back to the defaults. Textures added to the model later
get their own section with the defaults.

### Physics limit

The game cannot handle more than about 200 physics nodes per avatar: past that, hair and skirts
stretch to the floor, the model can disappear and the game can crash. Avatars with more are
converted with fewer, longer segments in their longest hair and skirt chains (the log says
when): they still swing to their tips, a little less smoothly.

### Texture folders (random textures)

The first time a model is converted, VRoidDiva also creates a folder named after it next to it
(`Sakura\` next to `Sakura.vrm`), with one folder per texture of the model, each holding the
model's own texture:

```
avatars\Sakura\Body_00_CLOTH\Body_00_CLOTH.png
avatars\Sakura\Hair_00\Hair_00.png
```

Put more pictures (PNG or JPG) into a texture's folder. Each time the game loads the avatar (every
song, the module screen), VRoidDiva.dll picks one picture at random from every folder that holds
more than one, from all of its pictures, and hands it to the game in place of the texture. A
picture is laid on the model the same way as the texture it sits with, so draw it over that
texture as a template (another size is scaled to fit). Performers wearing the same module in the
same song share the pick, because the game loads the texture once for all of them.

The texture's section in the material settings file counts for every picture of its folder. Only
when a folder holds a single picture can a `.txt` with the same name (`Body_00_CLOTH_red.txt`
next to `Body_00_CLOTH_red.png`) give it its own settings, with the same lines as the material
settings file, e.g. `gloss = 0.4` or `opacity = 0.8`. Adding or changing a picture converts the
avatar again once, at the next start; each pick is noted in `VRoidDiva-runtime.log`.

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
  layered over the character's stock hair parameters. The avatar's own VRM spring
  colliders (spheres and capsules) are recreated as the game's ball and capsule
  collisions at the same places and sizes; only body parts the VRM leaves uncovered under a
  skirt (hips, thighs) get collisions fitted to the avatar's mesh. Parts named "skirt" in the
  VRM (including shirt and coat tails) use skirt physics.
- **Lip sync with the avatar's own blend shapes.** The face is deformed only by the
  avatar's VRoid mouth blend shapes **A, I, U, E and O**. No bones are added to the face.
  The game still animates the character's hidden lip bones from each song's mouth data.
  Every frame, `VRoidDiva.dll` reads those lip bones and works out which shape to show
  and when. How far the lips are apart gives the opening; how far the mouth corners are
  apart tells wide shapes (I, E) from rounded ones (U, O). The DLL then blends the
  matching blend shapes into the avatar's face mesh on the GPU. If an avatar lacks one of
  the shapes, a partly opened A is used in its place.
- **Blinking, expressions and eye movement.** The game animates the hidden face bones
  (eyelids, eye rims, lashes, brows, mouth corners and eyes) from each song's expression and
  eye data. `VRoidDiva.dll` reads them every frame. It learns their neutral position while the
  performer is on stage, the way the face sits most of the time, and compares each frame with
  it. Closing eyelids show the avatar's **blink** shape (one eye: **blinkLeft/blinkRight**).
  Raised mouth corners show **happy** with closed eyes, or **relaxed** with open ones. Lowered
  brows show **angry**, raised brows show **surprised**, and lowered mouth corners show **sad**.
  The avatar's eyes turn as far as the game's eyes do: the vertices skinned to the VRM eye bones
  turn about the eye bone, as the bone itself would turn them. Avatars whose eyes look with
  blend shapes use **lookUp/Down/Left/Right** instead.
- **Every performer at once.** Each performer has its own face. Several performers can wear
  the same avatar: each extra one draws from its own copy of the face mesh. A hook on the
  game's mesh draw tells them apart by where the face is.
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
  please open an issue and attach `mods\VRoidDiva\VRoidDiva.log` (and `VRoidDiva-last-conversion.log`, the log of the last start that converted an avatar).
- **The face depends on the game version.** It reads the game's performers at fixed
  addresses for Mega Mix+ version 1.03, the current Steam version. On any other version,
  the face turns itself off (see `VRoidDiva-runtime.log`) and the rest of the mod still
  works. The rules that map face bones to blend shapes are tuned estimates. They have not
  been tuned against the real game, which makes them the part most likely to need
  adjusting. The runtime log lists what the face bones did and which shapes they gave
  during a performer's first 15 seconds on stage.
- **Shading.** VRoid's MToon toon shading (outlines, shade color, rim light) is replaced
  by the game's standard cloth and skin shaders using the avatar's base color textures.
- **Feet.** Each joint follows the game's rotations at the avatar's own lengths, so an
  avatar with much shorter or longer legs than the character may float slightly or dip into
  the floor in crouching poses.
- **Module select picture.** Without a PNG next to the model, a new module has no picture on the select screen.
- **IDs.** Each avatar gets a module ID, item number, costume ID, object set, object and
  texture IDs that neither the game
  (including DLC) nor any other mod in your `mods` folder uses. Module IDs stay below 2000,
  because older versions of DIVA Mod Loader crash at start-up with higher module IDs, and
  object and texture IDs are small numbers, because the game's databases size their tables
  by the highest ID. If
  you install another module mod later and it takes the same IDs, re-save the avatar's
  `.vrm` or its settings file; the avatar then gets new IDs at the next start.

## For developers

The mod has two parts:

- `src/VRoidDivaLoader/loader.c` builds `VRoidDiva.dll`, which DIVA Mod Loader loads.
  Its `Init` runs the converter before the game reads its databases. For lip sync, `D3DInit`
  hooks `ID3D11Device::CreateBuffer`. The hook recognises each avatar's face vertex buffer
  by its exact vertex positions and creates it as an updatable buffer. `OnFrame` then
  reads each performer's face bones and rewrites the face vertices with the blended
  blend shapes. The converter writes the blend shapes and the neutral face to
  `morph/*.vdm`. `src/VRoidDivaLoader/hook.c` is a small x64 function hook for the game's
  sub-mesh draw. It moves only instructions it fully decodes and otherwise refuses the hook.
  With the hook, extra performers wearing the same avatar draw from their own face buffer.
  The DLL also hides the character's base head, which costume items do not replace. The
  `.vdm` format can carry a runtime retargeting table (off by default: the game evaluates the
  constraint blocks itself).
  `src/VRoidDivaLoader/morph.c` holds the platform-independent part, which is tested by
  `tests/native/morph_test.c`.
- `src/VRoidDiva.Converter` is the C# converter (`VRoidDivaConverter.exe`, self-contained),
  built on [MikuMikuLibrary](https://github.com/blueskythlikesclouds/MikuMikuLibrary), which
  is included as a git submodule. It writes DIVA Mod Loader `mod_` databases (object and
  texture databases, item and module tables, `lang2/mod_str_array.toml`) plus the object set
  and osage skin parameters, and caches each avatar in `cache/` so it only converts once.

```sh
git clone --recurse-submodules https://github.com/CSTestCS/VRoidDiva
dotnet test tests/VRoidDiva.Tests          # set VROIDDIVA_SAMPLES to a folder of .vrm files
cc -I src/VRoidDivaLoader tests/native/morph_test.c src/VRoidDivaLoader/morph.c -lm -o morph_test && ./morph_test
build/package.sh                           # needs x86_64-w64-mingw32-gcc; writes release/VRoidDiva.zip
```

Third-party licenses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
