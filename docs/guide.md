# Angel9 guide

Everything Angel9 does, in detail: what decodes, how each part of the app works, every
command-line option, and what is verified and what is not. For a short overview, see the
[README](../README.md).

Angel9 was called Rpf9 until 2026-11-27 and Edge9 until 2026-11-30.

## Status

Early. Tested on synthetic archives built to the layout other tools describe, on part of a
real game install that was incomplete (2026-11-26), and on a complete install of 209 GB
(2026-11-27): 22 archives, about 1.2 million entries, and 57 texture pools with 357,115 textures.

On the real files, these all decode:
- archive scanning;
- texture pools: 357,017 of 357,115 textures decode at full size, with arrays, volumes and cubes; the other
  98 are HDR textures whose top level is packed with BCPack BC6H, shown at their largest readable level;
- all 6,738 textures of the 2,603 texture dictionaries;
- drawables and drawable dictionaries, with textures from the pools;
- skeletons, stored normals and skins (every skeleton of the weapons, characters, animals and
  clothes reads), and 99.99% of the animations in anim.rpf's clip dictionaries;
- all 2,715 character wardrobes in packs.rpf (612,950 items, 89,202 outfits): 99.6% of the parts
  they name are models in the archive, and 96.8% of the 45,974 whole looks have every part;
- vehicles' rigid parts (doors, panels, wheels' hubs) on their bones;
- PSIN and 0DRP metadata, and text tables;
- AWC audio: all 7,160 containers of audio.rpf and their 1.6 million streams read; every Opus
  stream checked decodes to its stated length (all 3,116 music rows, 101 hours);
- Bink 2 video: Angel9's own decoder decodes every frame of all 515 videos in movies.rpf
  (425,440 frames, revisions n and j, alpha included) without an error, and their 229 sound tracks.
- the map placements: every entity, prop batch, interior and archetype, with counts that match
  the published censuses (`angel9 world`, and the app's Map).
- collision: 92,175 of the 92,199 collision bounds (half a billion polygons), all 27,644 navmesh
  tiles, and the road graph's 63,808 path nodes (`angel9 bounds`, `navmesh`, `paths`, and the Map).
- scripts: all 1,012 script-data trees and the object graph in script.rpf (`angel9 script`, and the
  Script tab). The compiled scripts are encrypted by the game: Angel9 lists 758 of the 760
  protected files in script.rpf and story000_script.rpf, but does not decrypt or disassemble them.

`docs/format-notes.md` lists what was confirmed, what was new, and what is still unknown.

What works:

- Opens files of any size in constant memory and scans them for contents.
  - Open files, or a whole game folder: its archives and those in the folders below it.
  - You can also drop files or folders onto the window, or pick from the recent list.
- The overview (Overview at the top of the sidebar, the View menu or Alt+Home): a game folder
  opens on it rather than on an archive's bytes.
  - What the game holds, by kind (models, characters, textures, clips, collision, navmeshes,
    placements, metadata, text, audio and video), with counts and the archives that hold most; each
    links there.
  - Big ways in: the Map, Search, the texture pools, models, characters, clips, audio and video,
    collision.
    A way in shows the category with its first entry in the tab that suits it, and Back returns.
  - Recent places, and the folders and files opened before.
  - The background passes (archives, texture usage, clips, collision and navmeshes, sound names,
    the search index, the map's world), each with its progress and, while it runs, about how long
    is left. The status bar shows the same in one line while something runs; a click lists them.
  - While an archive is scanned, its line, its bar and the time left all describe that archive
    and its stage: first walking the file ("Scanning levels.rpf: 45% of 70.9 GiB, 210,000 streams
    found"), then naming what it found ("Naming the entries of levels.rpf: 12,000 of 524,615").
    The time left comes from that archive's own rate, so it starts again for the next one.
- Caches scan results, so an archive is only scanned again after it changes. The cache knows an
  archive by its size, its modification time and a fingerprint of three 4 KiB blocks (start,
  middle, end), not by where it is: a game folder that is moved or copied (keeping the files'
  times, as Explorer and `Move-Item` do) opens from the cache without a rescan.
- Browsing:
  - Lists each resource once. Its blocks are found as separate zlib streams and folded together.
  - Each entry gets a type: drawable, fragment, drawable dictionary, texture dictionary, 0DRP or PSIN metadata, text table, XML, and clip dictionary (once the archive's clips are catalogued).
  - The sidebar has two tabs, Archives and Texture pools, and each keeps its own selection.
  - The Archives tab shows the open archives in their folders as on disk: in a game folder,
    `pack` (with a folder for packs of several archives) and then the main archives.
  - Each archive groups its entries into models, textures, metadata, text and XML, other
    resources and other data, with counts.
  - Selecting an entry opens the tab that shows it: Model, Textures, Text, Media or Hex. If you pick Hex or Details yourself, the tab stays put until you pick another.
- Audio and video: Bink 2 videos and AWC audio containers are stored uncompressed, and are
  found by their headers, which give their length.
  - Videos play in the Media tab, decoded by Angel9's own Bink 2 decoder, with their sound:
    Play or Space, Stop, Left and Right seek 5 seconds, comma and full stop (or the ◀| |▶
    buttons) step one frame, and the bar under the transport seeks (it shows the sound's
    waveform). The picture keeps to the sound's clock, at the video's own rate (30 fps; 4K too).
    Videos with alpha show it over a checkerboard. Beside the picture: size, frames, frame rate,
    keyframes, alpha and sound. Export… → "Frame shown, as PNG" saves the frame on screen.
  - For an audio container it lists every stream with its name, codec, rate, channels and
    length. A multi-channel sound (music, podcasts, talk) comes first, its channels indented under it.
  - Audio plays in the app: Play or Space, Stop, Left and Right seek 5 seconds, a waveform to
    click or drag through, a level meter and a volume slider. Opus is decoded in the app
    (Concentus), XMA2 by Angel9's own decoder, and both play through OpenAL Soft, which runs on
    Windows, macOS and Linux. Playing
    starts within a few milliseconds; long music streams are read as they play. A multi-channel
    sound plays all its channels together; select one of its rows to hear that one alone.
  - Export… writes the selected stream as WAV (decoded, 16-bit), as Ogg Opus (the packets as
    stored) or, for XMA2, as WAV or as the XMA2 RIFF file it is stored as (FFmpeg reads it).
  - Exporting an audio entry writes one `.ogg` per stream (`.wav` for PCM, `.xma` for XMA2).
    Videos export as `.bk2`, which RAD Video Tools plays.
  - Names: once audio.rpf is scanned, its sounds are named from the game's audio config and
    data.rpf's text tables (about 3 seconds, then cached): songs as "Artist – Title" with their
    station, adverts, idents and DJ lines by station, podcast episodes and talk-show parts. The
    entry list shows the names (search finds them too), and so does the Media tab.
  - Radio: with audio.rpf open, the Media tab's Radio button lists the game's 24 stations and
    their songs (or every track: adverts, idents, DJ lines, talk). Double-click a track to play;
    the radio plays on to the next. DJ mixes list their songs, with times, in the tooltip.
  - The filter takes `type:models kind:xml size:>1mb -exclude` (Ctrl+F). The columns sort.
  - A context menu exports, extracts, copies names or offsets, and jumps to the bytes.
- Hex view of a whole archive or of one decoded entry, with mouse and keyboard selection,
  copy as hex, text or offset, and a data inspector (integers and floats, either byte order).
  Shown as stored, the selected entry's bytes are highlighted.
- Text preview of text-like entries (UTF-8 or UTF-16), limited to the first 512 KiB.
- Textures: puts texture dictionary resources back together from their blocks, reads
  `.ttpf` texture pools, undoes the GPU tiling and decodes BC1–BC7 (including BC6H HDR)
  and the common uncompressed formats.

  Pool chunks packed with Xbox BCPack are unpacked for BC1, BC3, BC4, BC5 and BC7, using a
  port of bcpack-rs, which was checked against retail pools.

  The tiling patterns are AMD's, checked on the game for every element size (the other tools'
  variants give mips that do not match; see `docs/format-notes.md`).

  Shows any mip, and any slice of an array or volume, and exports PNG (one level) or DDS (every
  level, as stored).
- Cube maps (dictionaries and pools):
  - A cube opens as its six faces unfolded into a cross, each face labelled (+X, −X, +Y, −Y, +Z, −Z).
    Its thumbnail in the grid is the cross too.
  - Click a face to show it alone, or pick it in the face list, whose first entry brings back the cross.
  - Export PNG writes what is shown: the cross, or the one face. Export DDS writes a DDS cube with
    all six faces and every level, as do Export all and the command line (whose PNG is the cross).
- Texture browsing:
  - Opening a game folder (all its subfolders are searched) lists its `.ttpf` pools in the
    Texture pools tab, by folder (terrain, props, peds and so on), with counts and sizes. The
    shared pools are in `data/ttdb/<folder>`, and each pack's own in `pack/<name>/data/ttdb/<folder>`.
  - Select one pool, a folder (all its pools as one set), or All texture pools. All 57 pools of
    the game, 357,000 textures, open together in about 2 seconds.
  - The Textures tab shows them as a grid of thumbnails, decoded as they come into view, or as a
    list. Arrows, Page Up/Down, Home and End move through the grid.
  - A filter matches names, formats, sizes and shapes (`bc7 2048`, `array`, `cube`, `-bc1`).
    `usedby:house` keeps the textures of models whose name contains "house"; `is:named`,
    `is:unnamed`, `is:used` and `is:unused` keep what they say. Export all writes what the
    filter shows, named as the grid names them.
  - Pools store no names, only a key per texture. Angel9 finds which models use which texture
    (see below) and names a texture after what they say. In the game that names 19.5% of pool
    textures (a third of maps and props); the rest are called by pool and index
    (`terrain_0_7 #000123`). Under each texture the grid and list show the first model that
    uses it (`in tw4_27_house_14_lod +2`), and the details say which pool a texture is in and
    where its name came from.
- Which models use which textures: once an archive is scanned, its models are read in the
  background, and the status bar shows how far that has got; browsing goes on meanwhile. The
  result is cached like the scan, so the whole game takes about a minute once and 2 seconds after that.
  - The details of a pool texture list the models that use it ("Used by 3 models"). Click one
    to open its archive (if it is not open), select it and show it in the Model tab.
  - The Model tab lists every texture the drawable's materials use, with the shader parameter
    each fills and the pool it is in. Click one to show it in the Texture pools tab, selected.
  - Names: every material keeps its textures' names only as two hashes (a 32-bit joaat and a
    64-bit asset key). Angel9 tries the drawables' names, every run of their words with the
    suffixes the game uses (`_ab`, `_nm`, `_ma` and so on), and keeps a name only when both
    hashes match. Names of textures that dictionaries and models embed count too. These names
    join those from the name lists, so they also name textures in models and in exports.
- Metadata: PSIN files (with their checksum checked), 0DRP metadata resources and RBF0
  binary XML are shown as readable XML; text tables as text.
- Search everything (the search box at the top, or Ctrl+K): one box over the whole open game.
  - It finds models, characters (by name, and by what they are: `man`, `woman`, `dog`), pool
    textures (by name or asset key), textures in texture dictionaries, clips and clip
    dictionaries, placed models and map files, single sounds (every radio station's tracks, by
    title, artist, station and kind), text-table strings, collision bounds and navmesh tiles by
    their labels (`collision_m1477`, `navmesh_250_260`), and archive entries. Words match
    anywhere in a name, in any order; `-word` leaves out. A single letter finds the names that
    start with it.
  - Commands: the same box runs them. Typing `>` lists only commands; otherwise those whose
    title starts as typed come first, and others after the results. They switch between the
    files, the overview and the map (2D or 3D), turn each map layer on or off (saying whether it
    is on), set the time of day (`>dusk`, or type `time 21` or `14:30`), fly to a start view or
    bookmark, export the shown model (GLB, FBX or OBJ) or the entries, show the export jobs, compare
    game versions, rescan, open files or a game
    folder, and open the settings, the shortcuts, the name lists and the data folder.
  - Hashes: `0x…` (or 8 or 16 hex digits) finds whatever has that joaat or asset key, and a
    typed name also finds what its joaat and asset key name, such as an unnamed pool texture.
    The Hashes row shows both and Enter copies them.
  - Two or three numbers (`1200, -800` or `x, y, z`) go there on the map: the 2D map centred
    and marked, or with a height, the 3D view above the point.
  - Results come in groups (Models, Characters, Textures, Map, Clips, Sounds, Text, Files), with each group's
    count and what tells same-named results apart (the archive, the pool and position, the
    dictionary, the table and row, how often it is placed). Groups with a result named as
    typed come first. The arrows move, Tab jumps to the next group, Enter opens, "Show all"
    shows one group whole, Escape goes back or closes. Empty, the box lists the recent places.
  - Enter opens the right view: a model in the Model tab; a texture in its pool or its
    dictionary in the Textures tab; a placed model on the map with all its placements marked;
    a map file on the map with its entities marked; a clip playing on a model that fits it
    (the model of the rig it was made for, found by name, if the last model shown does not
    fit); a string selected in its table in the Text tab; a character put together in the Model
    tab; a sound's container in the Media tab with that stream selected; any other entry in the
    tab that suits it.
  - Results update as you type: 1–25 ms on the full game's 3.05 million items (see What to
    know). The index is built in the background from the indexes Angel9 already keeps, and
    the status bar shows its progress.
- Back and forward (the arrows beside the search box, Alt+Left and Alt+Right, or the mouse's
  side buttons): every jump (from search, the Related panel, a texture's "used by", a model's
  texture list, the map's "open model", or the overview) remembers where you were, as a browser
  does.
- Keys: F1 (or `?`) shows every shortcut, by where it works. The same key does the same kind of
  thing everywhere: Ctrl+F finds in what is shown (the entries, a pool's textures, or the map's
  placed models), Escape clears a filter or closes, Home frames the whole thing, Enter opens.
- Settings (File → Settings, Ctrl+,): export formats, the theme and the interface size, Related,
  Larger view, the map's panels and a reset of the layout, name lists, and Angel9's data folders
  with how much each holds.
- Appearance: the theme follows the system's light or dark setting, or is set to Light or Dark
  (Settings, or Ctrl+K "theme"). The interface size draws everything in the window at 100, 125,
  150 or 175% on top of the display's own scaling (Settings, View → Larger and Smaller
  interface, Ctrl+= and Ctrl+-, Ctrl+0 for 100%); the GPU views render at the full resolution of
  the larger size. Menus, pop-ups and dialogs keep the display's size. When the width runs out
  (a narrow window or a large size), the search box shrinks, the Model tab's and the map's
  toolbars wrap onto a second line, and the overview puts its two columns one under the other.
  Checked at 100, 125 and 150% in both themes on Home, Files, Model (with a character), Media,
  Textures, Map 2D and 3D and Settings, on the full game; real 125% and 150% display scaling
  was not tried (the test PC runs at 100% and its settings were left alone).
- Related (on at first; the Related button at the top turns it off): what is linked to what you
  are looking at: a texture's models; a model's textures (with their pools), its placements and
  the clips that fit it (a click plays one on it); a map file's entities; a placement's model,
  LOD parent and children and map file; a clip's dictionary and the rig's model; where a
  collision bound or navmesh tile is on the map. Each line goes there. It sits under the
  sidebar's tree (so it takes no width from the previews; hidden on the overview) and, on the
  map, under the inspector, where it lists only what the inspector does not show: the model's
  textures and its other placements. Its height is remembered.
- Map (the Map button at the top right, or View → Map, Ctrl+2): the open game folder's world,
  from above and in 3D. It is read the first time it is shown, from the world cache in about
  a second (or built once, in about a minute, with progress).
  - Layout: find and bookmarks on the left, the map or 3D view in the middle, the inspector with
    Related under it on the right. Buttons at the ends of the map's toolbar fold either panel
    away; their widths are remembered, and while the window is too narrow for the view to keep
    520 px they fold by themselves (the left first). The toolbar is one row: 2D or 3D, the 2D
    colouring or the 3D time of day, Layers (every layer in one menu, with how many are on) and,
    in 3D, View (speed, detail, V-sync).
  - The 2D map draws every placement top-down: as points, or as their turned footprints once
    zoomed in, by LOD level (detailed, LOD, SLOD, props, interiors), as density, or as shaded
    height. Map files of detailed entities can be outlined. The Water layer paints the game's
    sea and lakes (its water quads) under the placements, and Relief the land under everything:
    the game's own height map (2048 × 2048 cells of about 10 m), coloured by height and
    shaded as if lit from the north-west, read once and cached. Drag to move, wheel to zoom about
    the pointer, Home for the whole map; it redraws in the background in 20–60 ms, and moves
    the last picture at once meanwhile. Click selects; double-click flies there in 3D.
  - The 3D view streams the world around the camera by the game's own LOD distances: detailed
    models close up, their LOD and SLOD stand-ins farther out, prop batches' finer and coarser
    rungs (trees, then their imposters) by distance, all instanced; a stand-in stays until
    the rung below it has loaded, and what a stand-in in view waits for is loaded even if
    nothing draws it (a middle rung) or it is out of view. Once the view has been quiet for
    three seconds, memory the loading took for a while is given back (at most every 30 s; if
    the last time was too recent, as soon as 30 s have passed, while the view stays quiet). Textures come from the pools by asset key. Fly with W A S D,
    Q and E (Shift is faster), drag to look, the wheel or the slider sets the speed; Detail
    scales the LOD distances. Click selects, and the selection is tinted orange. The line
    under the view gives the frame rate, CPU time, draws, instances, triangles, GPU memory,
    what the streamer chose and the lights in play.
  - It looks like the world, not a model viewer: a sky (gradient, sun, at night stars and
    the moon), sunlight and sky light on the models' normal maps, haze in the sky's colours,
    and filmic tone mapping. The Time slider (0:00–24:00) moves the sun along a midsummer
    path, so dawn, golden hour, dusk and night come at the hours the game's timecycle implies.
    The sea and lakes are drawn from the game's water quads, and rivers, canals and pools
    (models in the water bucket) with the same water: the sky reflected by small waves over a
    deep colour. At night the world's lights glow: 495,000 far lights (street lamps and
    windows, all over the map) and the lights of the models and entities near the camera,
    lights hung on a model's bones too, each only in the hours it is lit. Mark lights marks
    every light near the camera with a diamond in its colour, by day too. Water and lights are
    read in the background the first time (lights in about 15 s) and cached.
  - Effects, each with its own switch in Layers (all on by default):
    - Sun shadows: three cascades (to 40, 160 and 600 m, sharp close by), drawn again only
      when the camera has moved out of a cascade's margin or the sun has moved.
    - Lamp light: at night, the lamps lit at that hour within 380 m light the ground and walls
      around them (their own reach and colour; spot lights keep their cone), sorted into a
      grid of 16 m cells around the camera.
    - Bloom: bright parts (lamps at night, the low sun) glow into their surroundings.
    - Game's sky colours: the sky, the sunlight and the ambient light in the colours of the
      game's timecycle (its Sunny weather): its atmosphere worked through (the game keeps no
      sky colours, only a physical sky and tints per hour), then its tints for the hour. How
      bright each is stays Angel9's (the game's exposure and light units are not known), and
      so does the sun's path. Off, Angel9's own sky colours are used.
    - Grass: grass, weeds and ground litter within 90 m of the camera, every instance up to
      45 m and fewer beyond; the map files with grass nearby are read in the background as
      the camera comes near (a few hundred milliseconds for a district), and let go again
      beyond 3 million instances held. Grass casts no shadow. The readout counts it.
  - Search finds models by name words (or a 0x hash) among everything placed, with how often
    each is placed; choosing one marks all its placements on the map and lists them.
  - The inspector shows the selected entity or prop: archetype, LOD level and distances,
    position, rotation, scale, model and map file, with its LOD parent and children as links,
    and buttons to open the model in the Model tab, open the map file's metadata, fly there,
    show it on the map, or copy its position.
  - Start views (the whole map, and the five busiest districts) and bookmarks, kept in
    `%LOCALAPPDATA%\Angel9\map-bookmarks.json`, fly the 3D view there.
  - Measured on the full game (a high-end desktop PC, Release, V-sync off), flying for
    six seconds through the densest district (3,000 entities and 115,000 props chosen,
    3,000–4,900 draws, 2.4–3.5 million triangles) from its start view: 109–346 fps at noon
    while it streams in (2.9–9 ms of CPU time per frame), 269–327 fps at 22:00 with every light
    glowing (before shadows, lamp light, bloom and grass). With them, drawn off-screen at
    1600 × 900 with 4× MSAA and read back each frame (median of three runs): the district's
    start view takes 11.3 ms at noon and 12.5 ms at 22:00 with every effect on (10.3–12.2 ms
    without them); each effect alone is within the runs' spread (about ±1.5 ms) there, lamp
    light about 0.7 ms at night. At street level with 57,654 grass instances near the camera,
    everything on takes 13.9 ms at noon and 14.2 ms at 22:00 (p90 17.4 ms); grass adds about
    2.4 ms. The 2D map of the whole world draws in about 21 ms. Memory (private bytes, 45 s
    after choosing the district): the app with the game folder open uses 1.5–1.6 GB, the 2D map
    2.3 GB, the 3D view of that district 4.8–6.3 GB (4.6–5.1 GB without this release's effects;
    what is given back after loading varies between runs), with 1.26 GiB of models and
    textures on the GPU (budget 3 GiB; 2.3 GiB after going down to a street from there);
    Collision and Paths add 1.8 GB and 0.3 GiB. Textures are uploaded at up to 1,024 pixels.
  - Not yet: entity sets that scripts switch; weathers other than Sunny and the timecycle's
    URBAN region; grass tinted by the ground colour it stores, or leaning with the ground (what
    its two "normal" bytes hold is not known); shadows in the Model tab (it is lit from the
    viewer, not by a sun).
  - Collision, Navmesh and Paths (in the Map's Layers menu, in 2D and 3D): see below.
- Collisions, navmeshes and road paths:
  - Collision bounds: 92,199 of them, in levels.rpf, story000.rpf and the minigame pack. They are
    found in the background once an archive is scanned (about a minute for levels.rpf on a hard
    disk, then cached), and listed under Collisions with a type and a label from where they are
    (`collision_m1477_408` is at −1477, 408).
    - The Model tab draws a bound with one colour per surface. The Legend tab lists each surface
      with its name and how many polygons use it; untick a line to hide it, or double-click it to
      show it alone.
    - A click on a polygon says what it is: the surface (by name, e.g. `TERRAIN_GRASS_LUSH`), its
      shape (triangle, box, sphere, capsule or cylinder), its material word, and the point.
    - Export OBJ or GLB gives one mesh per surface, each in its colour.
    - 99.97% decode.
  - Surface names: 240 of the 398 surface ids are named, from the game's material list in
    common.rpf (read when it is beside an opened archive) and 33 reported names. That names
    78% of collision polygons.
  - Navmesh tiles: all 27,644 of navmeshes.rpf, one per 128 m square, listed under Navmeshes.
    - The Model tab colours each polygon by what its flags say: water, road, beside roads, steep,
      open ground and so on.
    - A click shows a polygon's flags, corners, neighbours and tile.
    - What each flag means was worked out against the roads and the sea (see the format notes).
  - Road paths: the road and lane graph (63,808 path nodes, 145,518 links).
  - On the Map, the three toggles draw each in 2D and 3D:
    - Collision near the camera in 3D, coloured by surface. On the 2D map, the bounds' boxes,
      and close up their polygons from above.
    - Navmesh tiles near the camera in 3D. On the 2D map, tile outlines, and close up (from
      1.6 m per pixel) their polygons.
    - Paths as lines coloured by road class, in 3D within 900 m.
    - Models hides the map's own models, so collision shows on its own, opaque.
    - A click on a layer shows in the inspector what is there: the surface and shape, the
      navmesh polygon's flags, or the path node's speed limit, flags and links.
    - Bounds and tiles stream like the world's models, nearest first, within the GPU budget.
  - The `*_bvh4` archives (core_bvh4.rpf, 7.7 GB) turned out to be ray-tracing structures that the
    GPU fills in at run time, not collision. They are typed as such and not decoded.
- World (command line and library; the Map shows it):
  - Reads the game's map placements from its metadata resources into one world index: 2.3
    million entities in world space (with interiors placed), 716,000 prop batches with 26.6
    million instances, 1,700 interiors and 291,000 archetypes. Grass (226 million) is counted;
    the Map reads it from the map files near the camera only.
  - Links the LOD tree (map file parents, inferred parents, batch instances) and ties each
    archetype to the archive entry of its model: 99.7% of entities find their model.
  - Built in about 75 seconds for the full game on all cores, then cached: it loads in under a
    second, in about 500 MB. Prop instances stay in the cache file until asked for.
  - Queries by area (a loose grid at several cell sizes, about a millisecond per query) and by
    archetype; the LOD tree's parents and children.
  - `angel9 world stats` prints the counts and the checks behind them; `query` and `export`
    (CSV or JSON) give entities, batches, instances, archetypes and map files.
- Models: drawables, fragments and drawable dictionaries are decoded, at any level of detail:
  - positions, float or packed;
  - normals as stored (octahedral), where the vertex buffer has them;
  - texture coordinates, float or SNORM16;
  - vertex colours;
  - blend weights and indices with the bone palette, up to eight bones per vertex;
  - the skeleton: bone names, parents, rest poses and inverse bind matrices;
  - meshlet triangles;
  - each material's colour map and normal map.

  Textures are looked for in this order:
  1. the model's own resource;
  2. the texture dictionaries of every open archive;
  3. open `.ttpf` pools;
  4. the pools near an open archive: beside it, and under any `data/ttdb` folder beside it or up
     to four folders above it. That matches the game's layout, where a pack's pools are in
     `pack/<name>/data/ttdb` and the shared ones in `data/ttdb`.

  These other sources are only indexed once a model needs a texture it does not embed; the
  model then redraws when the index is ready. The model's notes say where each texture came
  from. In the real files, almost all textures are in those pools.

  They are drawn on the GPU (see GPU renderer below), with normal-mapped lighting, smooth
  shading, 4× multisampling and a ground grid. You can orbit, pan, zoom, fly, and toggle
  textures, wireframe, grid and smooth shading; the line under the view shows the GPU, the
  cost of a frame and what was drawn. Without a usable GPU the built-in software renderer
  takes over, which keeps 100,000+ triangles smooth too. Models export as GLB (one file, textures inside), FBX (binary
  7.4, one file, textures inside) or OBJ with MTL and PNG
  files, turned from the game's Z-up to the Y-up these formats expect. Normal maps are flipped
  to the OpenGL convention those formats use. The Textures tab shows a model's embedded textures.
- Skeletons and animations:
  - **Skeletons.** Weapons and vehicles carry their own skeleton. An animal's or a person's
    parts (body, head, clothes) are skinned to a skeleton kept in another fragment. Angel9 finds
    it in the same archive:
    - first the fragment named like the part (`crm_dog_poodlestandard_f_00` for
      `crm_dog_poodlestandard_f_00_body_00`);
    - otherwise the body whose bones sit where the part's vertices are, with the body code in
      the name (`_mr1_` a man, `_fr1_` a woman, `_mk1_` a child) settling close calls;
    - a part's own cloth bones are kept, hung under the body's.
  - **Bones in the Model tab.** The Bones tab lists the bones as a tree. Bones (in the toolbar)
    draws the skeleton over the model; picking a bone highlights it in amber, with its children
    and its axes.
  - **Clips.** Angel9 finds the clips of every open archive in the background, so open the game
    folder or anim.rpf: anim.rpf has 52,923 clip dictionaries with 294,836 clips, and
    story000.rpf 145,865 more. The first time takes about 20 seconds per archive; after that
    the animation cache answers at once.
    - Clip dictionaries get their own type and name in the entry list, under an Animations
      category (`type:anims`).
    - The Clips tab lists every clip that fits the model's skeleton: those whose dictionary
      names the model's kind ("dog") come first, then those made for the same skeleton. A
      filter takes words and `-word`.
    - Picking a clip plays it. The timeline under the view has play and pause (also Space in the
      view), a frame back or forward, a slider to scrub, the time and frame, a speed (0.1× to
      2×), and Loop. Clips that move the character are shown in place, or moved along by the
      clip's mover with "Move with the clip (root motion)" in the Clips tab: the character walks
      off the way it faces from where it stood, and starts again there when the clip loops.
  - **A selected clip dictionary** lists its clips and plays them on the last model shown with a
    skeleton, from any archive, saying how many fit.
  - **Drawing.** The GPU view skins on the CPU and uploads the moved vertices, in parallel for
    big meshes (a dog: 0.3 ms per frame at 144 fps).
  - **Export.** Export GLB writes the skeleton as joints with inverse bind matrices, four weights
    per vertex and, while a clip plays, that clip as an animation sampled at 30 frames a second.
    With "Move with the clip" ticked the joints hang under a "mover" node that carries the clip's
    movement, so the file walks too (cs_artim walking: 3.3 m in 2 s; valid in SharpGLTF's strict
    validation).
    Export FBX writes the same: the bones as LimbNodes, a skin with a cluster per bone (every
    weight, not just four), the bind pose, and the clip as an animation stack with Euler curves.
    FBX keeps the clip in place: root motion goes into GLB only.
  - Checked on the full game: a dog begging, a woman's jumpsuit walking, a BMX's track stand and
    an ambulance's stretcher clip.
  - Not done: the other 8,579 dictionaries in anim.rpf (probably motion-matching data), facial
    animation (face clips move no bones on people: they drive the game's face networks, which
    Angel9 does not read), and skinning on the GPU.
- Characters and vehicles (the Model tab's Parts tab):
  - **Characters.** packs.rpf holds a wardrobe for each of its 2,715 characters (people and
    animals): the parts each is made of, the clothes and colours it can wear, and whole looks.
    Once the archive is open they are named after their characters (`cs_artim`,
    `crm_dog_poodlestandard_f_00`; ambient people by body and number, `man 0233`) under a
    Characters category (`type:characters`). Selecting one shows it put together.
  - **A character's part** (a head, legs, a T-shirt) shown alone lists in the Parts tab the
    characters that wear it (with a filter); picking one shows that character whole.
  - **Putting together:** every part of the look is read (in parallel), dressed with the textures
    the wardrobe gives it (skin tones, an animal's coat), and joined on the body's skeleton
    (`ambient_malebody` for "_mr1_", `ambient_femalexxl` for "_fo1_", an animal's own fragment).
    The rigs parts bring (eyes, cloth) hang under the body bone nearest them.
  - **The Parts tab** chooses the look (the fullest first), the detail (each part comes as three
    dictionaries: High, Medium, Low), and per slot whether it shows, which of the wardrobe's items
    fills it, and how it is worn (a shirt tucked or not, sleeves rolled, left or right). Notes say
    what is not drawn and why. "Show the part alone" goes back.
  - **Clips** list and play on the whole character as on any skinned model (cs_artim: 313,969 of
    442,173 clips fit; 144 fps, 1.3 ms of CPU per frame, the display's limit). Clips move the
    body's bones only, not its helper bones (prop holders, look and aim helpers, IK targets),
    which a walk throws metres away.
  - **Vehicles.** A vehicle's fragment (`ambulance_hi`) shows with its wheels: a rim and a tyre
    from the game's shared library (`rim_*`, `tyre_*`), scaled to the size its low-detail shell
    (`ambulance`) shows and placed on each wheel bone (wheel_lf, wheel_rr, a bike's wheel_f…).
    The Parts tab picks the detail (`_hi`, `_mid`, none), the rim, the tyre, and whether wheels
    show. A slider opens the doors (outwards), the bonnet and the boot (upwards) about their bones.
  - **Grooms** (strand hair, beards, brows, lashes, body hair, fur): packs.rpf's 20,010 grooms
    are read. A groom selected in the entry list shows in the Model tab as strands at rest: its
    guide strands and as many of the strands the game grows between them as fit 48,000 vertices,
    as ribbons lying along the skin, wider where fewer are drawn, in a plain brown (grooms keep no
    colour). The caption says how many guides, points and bones it has and how many strands the
    game grows from it.
  - **Export GLB** and **Export FBX** write the whole character or vehicle: one skin, every part, and the clip
    being played. Checked: cs_artim with a walk clip, the poodle and the ambulance pass glTF
    validation (SharpGLTF 1.0.6 in strict mode, run outside this repository).
  - Checked in the app on the full game: cs_artim (a man) and cs_shanese (a woman) from the
    Characters list and from a part's "Worn by" list, cs_billy's second look with a part hidden
    and long sleeves, a poodle, the ambulance with its doors open, and cs_artim walking along
    (billy's walk, root motion on). That walk found two faults, now fixed: a spine bone decoded
    half round (the head ended below the pelvis; main has it too) and the eye caps staying behind
    as the body walked on.
  - Opening a character reads its wardrobe, works out its slots and reads its parts on a worker.
    Meanwhile, a frame after the tab switches, the character's panels show, so their controls
    are built while the worker reads. The model then shows with the rows already there; more rows
    follow three a frame, and the rows are kept for the next character. The first character of a
    session (measured in the app, 2026-12-01): the window is held up at most 47–60 ms when the
    Model tab first shows (main: 59 ms), then at most 43 ms at a time while rows are added, where
    main held it 201–234 ms at once. From "Worn by" the first pick holds it at most 40 ms (main
    40–42 ms). Garbage collections pause the UI 25–55 ms about once a second while anything
    allocates (also on main), up to 86 ms for a full one.
  - Characters cost no measurable memory at start: 1,561–1,587 MB private 20 and 40 s after
    opening the full game, against 1,552–1,606 MB on main (2026-12-01, the two built back to back).
- Scripts (the Script tab): script.rpf and the packs' `*_script.rpf` hold archives inside
  archives. Once one is scanned, Angel9 reads its layout and its script data in the background
  (about 0.1 s for script.rpf and 0.3 s for story000_script.rpf), in memory only. It lists them
  under a Scripts category.
  - **Script data** (`scriptdata_…`, 1,012 in script.rpf): trees of tagged nodes with typed
    attributes (numbers, true/false, positions, hashed names), mostly placements with a position
    and a heading (in radians).
    - The Script tab shows the tree, all open. Click ▸ or double-click to close or open a row;
      Left, Right and Enter work too. A filter keeps the rows that match and the rows above them.
    - Beside the tree, the selected row's attributes are listed with their kind. A position opens
      the map there, and a hash that names something opens it.
    - Rows with a position have a pin: Show on map marks the point on the 2D map, Fly there
      looks at it from above in the 3D view, and Back returns.
    - XML shows the whole tree as XML; Copy copies it, Ctrl+C one line. Export… saves it.
    - Related lists the tree's places (each marks its point on the map). It also lists the
      models, textures, clips and map files its hashed values name, matched by joaat or by asset
      key: each value carries both. One tree's `Weapon` value, for example, is a texture in
      `ui/ttdb_ui`.
    - Names come from the name lists and a few words the script data uses (`position`,
      `heading`, `flags`…). Most tags and names are still hashes.
  - **The object graph** (`object_graph`, one in script.rpf): 30,683 typed records in 483 trees.
    The Script tab lists the trees; open one to see its records. Beside them are the selected
    record's words, as numbers or floats, or as pointers that Go to opens. Export… writes every
    tree as text.
  - **Protected files** (`protected_001`…, 757 in story000_script.rpf and 1 in script.rpf): the
    compiled scripts. The game stores them encrypted, and decrypting them needs its keys, so
    Angel9 lists them by where they are and how big they are, and does not decrypt or disassemble
    them. Show bytes opens one in the Hex tab, as stored. The headers count 760; two files end
    exactly where the next begins, so each shows with its neighbour.
  - Search (Ctrl+K) finds script entries by their names (`scriptdata_8058FDF3`, `protected_012`,
    `object_graph`), and opens them in the Script tab.
  - The UI stays responsive: opening the largest tree (484 nodes, 6,246 attributes), the object
    graph or the XML stalls the UI 28–41 ms against 28–35 ms with nothing happening (script.rpf
    open on its own).
  - Start memory with the full game open: 1,561 MB private at 20 and 40 s, as before.
  - Not done: decrypting and disassembling the compiled scripts; names for most script-data tags;
    the meaning of story000_script.rpf's own PSIN files; which interior entity sets scripts
    switch on (that is in the compiled scripts).
- Layout: drag the split between the entry list and the preview (a third and two thirds at
  first). Larger view (Ctrl+Shift+F) hides the list while the Model tab shows, so the view has the whole height. The
  split, Larger view, the widths of the sidebar, the Model tab's side panel and the map's panels,
  and Related's height are remembered in `ui.json`. The Model tab's drawable list folds away
  when there is none (a clip dictionary, a collision bound).
- GPU renderer (`src/Angel9.Render`): WebGPU through wgpu-native, on Vulkan (Windows, Linux)
  or Metal (macOS).
  - Textures go to the GPU as stored, BC1–BC7 (BC6H included) with every mip level, and
    are only de-tiled on the CPU; formats the GPU cannot take are decoded to RGBA instead.
    They load in the background, so a model shows at once and its textures follow.
    Levels up to 4096 pixels are used, where the software renderer stops at 1024.
  - Each view draws on its own thread, and only when something changes (or every frame while
    flying), so an idle view costs nothing. It sits in a native child window, so Avalonia
    controls cannot draw over it; menus, tooltips and popups can.
  - Colour maps are sampled as the sRGB textures the game stores them as, and lit in linear
    light. A shader's render bucket (the byte at +0x39) decides how its colour map's alpha is
    drawn: cut-outs for leaves and fences (alpha to coverage with 4× MSAA), blended glass and
    water, decals pulled slightly off the surface they lie on; opaque shaders ignore alpha.
  - Where the GPU has texture binding arrays (wgpu-native's native features; the card used for testing
    has them), every texture of a scene is bound once and each draw finds its material by
    index, which cut the CPU time of a city frame by about two thirds. Elsewhere each
    material has its own bind group (`ANGEL9_BINDLESS=0` forces that).
  - A click finds what is under the pointer by drawing instance numbers and distances for
    that one pixel (an ID pass), so it picks exactly what is seen, cut-outs included.
  - A scene is archetypes (a mesh at several levels of detail with
    its materials) placed by instances. Instances are culled against the view and given a
    level by distance on the CPU, in parallel for big scenes, and each archetype's visible
    instances are drawn in one instanced call per level and part. Archetypes can load on
    demand when first seen, nearest first, and the least recently drawn are evicted beyond
    a GPU memory budget.
  - A fly camera: W A S D, Q and E, Shift for speed, drag to look, the wheel sets the speed.
    In the Model tab, pressing a movement key starts flying from the orbit view; F, Home or
    a double-click goes back.
  - Help → GPU benchmark draws a synthetic city: 20,000 instances of 240 archetypes, 15.0
    million triangles at full detail, with frames per second and CPU time per frame. On
    the test PC (a high-end NVIDIA card, Vulkan; Release build, 1928 × 1111 with 4× MSAA,
    no VSync) it draws all 20,000 instances and 15.0 million triangles in 240 draw calls at
    360–396 fps (median of six one-second readings: 368), with about 0.5 ms of CPU time per
    frame. With VSync on it holds the display's 144 Hz. With levels of detail on, the same
    view is about 940,000 triangles at about 2,100 fps. For comparison, the macOS Metal
    viewer 6stars was reported at 35 fps with 20,664 draws and 15.4 million triangles, on
    other hardware.
  - `ANGEL9_RENDERER=software` chooses the software renderer; `ANGEL9_GPU_BACKEND=vulkan|metal`
    picks the API.
- Names: entries get readable names guessed from their content (an XML root element, a
  texture dictionary's texture names, a model's drawable name, a text table's first line).
  Hashed names in metadata, textures and models are named from name lists, which can be
  harvested from the archives themselves.
- Exports the selected or all shown entries (Export menu, Ctrl+E, Ctrl+Shift+E), each in a form that suits it:
  - models as GLB, FBX or OBJ;
  - texture dictionaries as one PNG or DDS per texture;
  - metadata as XML, and text tables as text;
  - anything else as its decoded bytes.

  The Textures tab exports every texture it lists, which is how a pool is exported. Raw
  extraction is still there, from the app or the command line.
- FBX: Angel9 writes binary FBX 7.4 itself (7.5, with 64-bit offsets, for a model near 4 GB),
  with no FBX SDK. A model has its meshes (normals, texture coordinates, and colours where
  nothing else colours a mesh), its materials with their colour and normal maps embedded as PNG,
  and with a skeleton its bones, skins, bind pose and the clip that plays. Y-up and metres, as in
  GLB. Export FBX… sits beside Export GLB… in the Model tab, and Models as FBX in the Export menu
  and Settings sets the format for exported entries and jobs.
  - Checked: every file is read back by Angel9's own FBX reader in the tests and on the full game.
    The poodle put together with its begging clip (272 bones, 6 skinned meshes, 196 clusters,
    159 curves, 6.7 MB) reads back with every vertex's weights summing to 1 and each cluster's
    bind matrices consistent.
  - **Not checked:** no other program has opened these files (Blender, Maya, Unity, Autodesk's
    FBX SDK or Assimp). The layout follows Blender's published description and what its exporter
    writes, but Autodesk's own reader in particular has not seen them.
- Batch export jobs: exports that run in the background, one after another, and carry on where
  they stopped if Angel9 closes or crashes.
  - Queue one from the Export menu: **Queue export of this archive…** (all its entries, or those
    the filter shows, each kind into its own folder: `models`, `textures`, `metadata`, `audio`,
    `video`, `other`), **Queue export of the selected dictionary…** (each model or texture of a
    drawable or texture dictionary as an item of its own), **Queue export of this texture pool…**
    (the textures the Textures tab shows) and **Export a map area…**.
  - **Export a map area…** (Map mode): the area the 2D map shows, or a square around the
    selected placement, as two corners you can edit; the most detailed placements only (the
    default) or every level of detail. It counts the placements and models as you type. The job
    writes each model once into `models/` and a `placements.csv` (kind, LOD, archetype, name,
    model file, position, rotation and scale in game space: metres, Z up) so a scene can be put
    back together.
  - Models in jobs share their textures: each texture is decoded and written once into a
    `textures` folder (`<archive>/model-textures` for an archive) and the models refer to it
    (GLB image URIs, FBX file names, OBJ `map_Kd`). A 250 m square of the city: 2,746 FBX models
    with 7,137 textures, 4.1 GB in 32 s; with each texture inside each model it was 16 GB in about
    3 minutes. A 1 km square: 14,378 models and 23,931 textures in about 2 minutes, none failed.
  - The status bar shows the running job, its progress and the time left; a click opens the Jobs
    panel, which lists every job (newest first) with Pause, Resume, Cancel, Show files, What
    failed and Remove. Export → Jobs… and Ctrl+K ("Export jobs") open it too.
  - A job lives in `%LOCALAPPDATA%\Angel9\jobs\<id>`: `job.json` (what, where, state),
    `items.bin` (every item, written once) and `done.bin` (each finished item's number, appended
    as it finishes). Resuming skips what `done.bin` lists. A job the app was running when it
    closed carries on by itself at the next start ("Running again after a restart"); one you
    paused waits for Resume. An item that fails is listed in `failed.txt` with the reason and does
    not stop the rest; a full disk stops the job with a message.
  - If an archive changed since the job was made (its size or date), the job stops: its entries
    may have moved. Make it again.
  - Checked on the full game in the app: a 250 m area as FBX queued, paused at 1,154 of 2,746,
    the app closed and started again (the job waited, Paused), resumed and finished; and a 1 km
    area closed mid-run at 1,598 of 14,378, which carried on by itself after the restart and
    finished with exactly 14,378 items in its done log. While jobs ran, the UI thread's longest
    pause was 8–26 ms in 5-second windows (one of 386 ms was seen in the first run, during a large
    garbage collection, before textures were shared), and the app's private memory stayed at
    2.3–3.2 GB with the map loaded.
  - Checked from the command line on the full game: a dictionary job (cheatcode_overlays in
    textures.rpf, 6 textures) and a pool job (ttdb_graphics, 912 DDS textures). In the app the
    archive, dictionary and pool items open a folder picker, which unattended checks cannot drive,
    so those three menu items were not run in the app; the map area (which takes a typed folder) was.
  - A whole archive is big: levels.rpf starts with map files that decode to about 6 MB of XML
    each. Filter first (`type:models`) to export just the models.
- Comparing game versions (File → Compare game versions…, Ctrl+K "Compare game versions"):
  what was added, removed or changed between two versions, archive by archive and entry by entry.
  - Each side is a game folder or a **snapshot**: one file (`.a9snap`, about 36 MB for the full
    game) holding every entry's size and content fingerprint, saved with "Save a snapshot of the
    new version…" or `angel9 snapshot`, so the install can be compared after it updates and the
    old files are gone. Snapshots go to `%LOCALAPPDATA%\Angel9\snapshots` by default; the newest is
    offered as the old version.
  - Archives and pools are matched by their path under the game folder. Entries have no stored
    names, so they are matched by content first (the same fingerprint, size and kind: unchanged,
    wherever it moved), then by the name read from their content (the same name with other
    content: changed); the rest were added or removed. Pool textures are matched by name, or by
    asset key where the pool keeps no name.
  - Fingerprints read as little as they can: a zlib stream ends with the Adler-32 of what it
    decodes to, so compressed entries are checked in full from their streams' last four bytes.
    Stored data (audio, video) and pool chunks are checked by their size and first and last 4 KB,
    or in full with **Deep**.
  - "Files of the same size and date are the same" (on by default in the app, `--trust-dates` on
    the command line) skips reading files an update did not touch.
  - The window lists the files that differ (or all of them), and the selected file's entries with
    their sizes and offsets; "Show in Files" opens an entry of the open game in the main window.
    Save report… writes every difference as CSV.
  - Checked: the full game against a snapshot of itself, every file read: 79 archives and pools,
    1,606,636 entries, no differences, in 101 s (command line) and 2 min 2 s (in the app). A fast
    snapshot of the full game takes 245 s. Added, removed, changed and moved entries are checked
    on synthetic archives (tests, and two generated versions in the app).
  - **Not checked:** only one version of the game exists here, so no real update has been
    compared.

What to know:

- The archive's own index is encrypted and not read. Entries are found by scanning for zlib
  streams and for Bink 2 and AWC headers, so they are named by offset. Anything else stored
  uncompressed is not listed: shaders.rpf, for one, yields a single entry.
- A resource's blocks are told apart from the next item by their spacing. On the real files
  this matched the resource's own block count for 99% of resources; most of the rest have
  blocks missing from the incomplete install (see `docs/format-notes.md`).
- BCPack BC6H (HDR, 68 MiB of the game's pool data, touching 134 textures; for 98 the top level) is not shown. Angel9 rebuilds
  its blocks, but 93% of them start from preset values the console's encoder keeps, which are
  not public (other tools fit their own). Those levels say so instead of showing wrong colours,
  and the Textures tab shows the largest level that can be shown (the smaller levels usually
  are not packed). SF16 textures are packed this way too.
- The fake-interior cubes of the maps pools show coherent faces that do not join at their edges
  in the cross; their shader samples them its own way.
- The small striped RGBA8 textures of the graphics pool are decoded correctly. They are per-frame
  colour tables of the TV, advert and news videos (one texel per frame, row by row), not pictures.
- Audio:
  - The 1,818 XMA2 streams (151 containers, mono at about 32 kHz, 221 minutes) play and export
    as WAV through Angel9's own XMA2 decoder, written from the format's facts (FFmpeg's code is
    LGPL, so it was read, not ported). Its output matches FFmpeg 9.1's on all 1,818 streams to
    within 5e-7 (see `docs/format-notes.md`). They are mostly not speech: 481 are 12-second loops
    of low sound (engines, ambience), the rest short clips. Multi-stream XMA2 and XMA1 are not
    supported; the game has none.
  - Speech keeps its hashes: of the 1.17 million stream ids, only the radio's 2,333 are named.
    Of the 3,116 music and streamed channel rows, 2,693 are named, 871 of them with a title (the
    rest by station and kind); 423 are not. Talk-station segments outside the five known shows,
    and track lists whose category is not known, show only their station.
  - A multi-channel sound with more than two channels is mixed to stereo (each stereo row left and
    right, mono rows in the middle, quieter as rows add up): what the channels are for is not known.
  - Sound output was checked on Windows only: macOS and Linux use the same OpenAL Soft library
    (shipped for both), but have not been run.
- Video:
  - No RAD output was at hand, so the decoder's pixels are not compared with RAD's. The evidence
    is that every slice of every frame ends where the file says, and that the frames looked at
    are clean. The colour conversion (BT.601, full range) follows the reference decoder's fit
    against RAD.
  - The rule for frames that store no alpha plane (filled from the frame flags) was inferred from
    the game's files; it fixed the last four videos that failed.
  - Seeking decodes from the keyframe before the target: usually tens of milliseconds, but up to
    about a second in long videos, since 280 of the 515 have a single keyframe.
  - No MP4 export (that needs an encoder); a video exports as `.bk2`, and its frames as PNG
    (`angel9 video frames`).
- Collision: 24 of the 92,199 bounds do not decode (their page map lies past their first block
  and nothing follows it); fragments' own bounds are not read; 2,815 bounds that belong to models
  are shown in the Model tab but not placed on the map, since nothing says which model they are
  for; 158 surface ids have no known name.
- Navmeshes: how tiles join is not known (no edge names a polygon in another tile); 27,482 other
  resources of navmeshes.rpf and its 9,625 metadata resources are not decoded; the meaning of
  some flag bits is a guess, said so in the legend.
- Paths in 3D are drawn over everything (the renderer's overlay lines have no depth test).
- Some 0DRP metadata resources store a part uncompressed (a second system block, or the graphics
  part), which carving does not find. Those parts are read from where they lie, so every 0DRP
  resource in levels, packs, story000, shared_minigame000 and data now decodes in full; the Text
  tab's notes say when a part was stored this way.
- A model's texture is only found if the file holding it is open or is one of the nearby
  pools; otherwise it is named and its mesh is drawn plain. The texture index is built again
  each session. It reads only the resources the scan marked as texture dictionaries (or could
  not tell), which takes about 2 seconds for an 18 GB archive.
- Files that are still downloading work as far as their data has arrived:
  - An archive whose header is still zeros is scanned anyway, and is marked "no header yet".
  - A pool whose header is missing cannot be read, and says so.
  - Textures in parts that have not arrived say so instead of failing silently.

  Scanning a 20 GB archive takes under a minute, and after that it loads from the scan cache.
- Only colour and normal maps are used; specular, emissive and tint maps are not. Normal
  maps are assumed to be DirectX style (green pointing down the texture), as other tools assume.
- Bones are not applied, so skinned and multi-part models show in their stored pose. Vertex
  normals are not decoded: the GPU renderer works out smooth normals from the triangles
  (Smooth, on by default), and the software renderer shades per face; both apply the normal
  map. Geometry drawn only
  outside the main pass (shadow and proxy meshes, as reported) is left out, and the model's
  notes say so.
- Guessed names are guesses: several entries can share one, and extraction adds the offset
  (`vehicles_0000001010.xml`). Hashes only get names that some name list contains. Name
  lists live in `%LOCALAPPDATA%\Angel9\names`: text files with one name per line, or
  tab-separated hash tables (hash, then names separated by `|`) as gta6-hash-database
  publishes them. Copy them there, or use Names → Add name lists; `angel9 names` harvests them
  from the game. Names harvested from the game's own files name only about
  1% of pool textures (most of the graphics pool, a quarter of the UI pools, none of the rest);
  names from the models that use them, 19.5% (see `docs/format-notes.md`). Peds, vehicles, UI
  and lighting pool textures are mostly not used by any model Angel9 reads, so they keep their
  pool-and-index names, and 17% of pool textures have no "used by".
- The community name lists gta6-hash-database (1.36 million hashes) and GTA6-StringsDatabase
  (580,000 archive item names), both MIT, add little for textures: 934 more pool textures
  (19.8% in all), most of them in the graphics pool (86% named) and the UI pools. They help
  metadata much more: in data.rpf's metadata they name 63% of the element names that were
  hashes. They take 2.5 seconds to load in the background and about 350 MB of memory.
  Neither list is in this repository; get them from their own pages.
- The usage index is kept in `%LOCALAPPDATA%\Angel9\usage-cache`, one file per archive (55 MB
  for the whole game), and is used only while the archive's path, size and time match. It
  costs about 200 MB of memory with the whole game open.
- The scan cache lives in `%LOCALAPPDATA%\Angel9\scan-cache` (the platform's local app data
  elsewhere). An entry is keyed by the archive's identity: its size, its modification time and
  a fingerprint (SHA-256 of three 4 KiB blocks, at the start, the middle and the end, and the
  length), and by the scanner's and namer's versions and options; any change misses. The path is
  kept only for reference, so the same archive in another folder finds its entry. Entries
  written before 2026-12 (keyed by path) are taken over the first time their archive is
  opened: at the same path, or after a move under the same file name with the same size and
  time. They are rewritten, keeping when they were scanned. File → Rescan (F5) or `--rescan`
  scans again; `angel9 cache --clear` empties it. Opening the full game from the cache takes
  3.4–3.8 s with the fingerprints, as before (measured against `main` back to back).
  The other caches (usage, clips, collision, wardrobes, search, world) are still keyed by path:
  after a move they are built again (a few minutes in all), but the half-hour scan is not.
- `ANGEL9_DATA` names another folder for all of this (a portable copy, or tests against a copy of
  the caches); while it is set, no folder is moved or renamed.
- Search keeps what no other cache has in `%LOCALAPPDATA%\Angel9\search-cache`: each archive's
  dictionary textures and text-table strings (read once: about 1 second for the whole game),
  and the world's placed models and map files (so placements are found without loading the
  world). Everything else comes from the scan, usage, pool, clip and world indexes. On the full
  game (24 threads, Release): 3,050,809 items (1.25 M entries, 442,000 clips,
  357,000 pool textures, 351,000 models, 279,000 placed models, 172,000 map files, 130,000
  strings, 62,000 clip dictionaries, 6,738 dictionary textures); built in about 1 second once the
  other indexes are loaded; 184 MiB of arrays. A query takes 1–3 ms for a rare word, 5–25 ms for
  a common one (`prop`: 124,000 matches), 10 ms for a single letter, and up to about 55 ms to
  show one group whole. The search runs on every core while you type and a newer query cancels
  an older one. With the whole game open, the app uses about 230 MB more than without search
  (1.26 GB against 1.03 GB private, 35 seconds after opening), and building it in the background
  causes no pause longer than 42 ms. `angel9 search <folder> --bench` measures it.
  - The index holds what is open: placements are searchable once the map has been read once
    (its world cache exists), and a texture dictionary's textures keep the names stored in it
    (keyed ones show as `texture_…`).
  - Clips play on a model of the rig their animations name. That needs the rig's model to be
    in an open archive under the rig's name (`crb_flamingo_american_m_00_body_00`); the bone
    fit the Clips list shows can still say a clip does not fit.
- The animation cache lives in `%LOCALAPPDATA%\Angel9\anim-cache`, one file per archive, and is
  used only while the archive's path, size and time match. Clip dictionaries are typed from it
  in memory: the scan cache does not change.
- The world cache lives in `%LOCALAPPDATA%\Angel9\world-cache`, apart from the scan cache. A
  world is used only while every archive's path, size and modification time match; `--rebuild`
  builds it again and `angel9 world cache --clear` empties the folder. The full game's file is
  1.2 GB, of which 850 MB are prop instances, which are read from it only when asked for.
- The physics cache lives in `%LOCALAPPDATA%\Angel9\physics-cache`, one small file per archive
  (where its bounds and tiles are, and the road graph's two resources). It is used only while the
  archive's path, size and time match. Entries are typed from it in memory: the scan cache does
  not change.
- The wardrobe cache lives in `%LOCALAPPDATA%\Angel9\wardrobe-cache`, one file per archive (2.4 MB
  for packs.rpf): each character's name and body, and which characters define which items and
  outfits and wear which parts, as sorted arrays. It is used only while the archive's path, size
  and time match; without it the archive's wardrobes are all read once (about 1 second for
  packs.rpf). A wardrobe itself is read only when its character is shown (the last 64 are kept).
  Settings lists it under Data as "Characters", with its size; deleting the folder is safe.
- In the world: entity and archetype flags are not decoded, the archetype's texture dictionary
  field is not identified, and which interior entity sets the game turns on besides each
  placement's defaults is not known. 96% of LOD parents in map files that name no parent file
  are found by an inferred rule. See `docs/format-notes.md`, Map placements.
- Characters and vehicles, what is not done or not known:
  - Clothes are drawn plain or in the tint their wardrobe gives: their colour slot names a black
    placeholder, and their colours come from layered materials (a material map, palettes) that
    Angel9 does not decode. Skin, eyes, teeth and animals' coats are textured.
  - Hair, beards, brows, lashes and fur are strand grooms (their drawable is one stand-in
    triangle) and are not drawn on characters: the game names a part's grooms by file name, and
    only the archive's index, which is encrypted, ties names to files (see `docs/format-notes.md`,
    Grooms). A groom shows on its own: there is no list of them yet, they are unnamed resources
    of packs.rpf between offsets 0xF1264010 and 0x113A3B010. Watches are left out: they hang on
    bones the body keeps at its feet (`Watch_Root`), which the game moves onto a wrist at run time.
  - A look names the shared base head with the character's own textures; a character's own head
    model (`cs_artim_head_…_full`) is in no look, and whether the game reshapes the base head is
    not known.
  - Characters' names are Angel9's, from the parts (the archive's index, which would name them, is encrypted); 609
    ambient people are called by body and number. Ctrl+K does not find characters yet; the
    entry filter does (`type:characters cs_`).
  - Category names are known for a few hashes (shoes, pants, HAIR, eyes, teeth…); other slots are
    named after their part (`necklacemulti`).
  - Which rim and tyre a vehicle has, and its paint, are in data Angel9 does not decode (the
    vehicle list keeps them in maps; common.rpf's `palette_indexed_recipe_tints_array.xml` names
    paint recipes): the wheels are a guess you can change, and paint is not shown. Vehicle mods
    and damage parts (`ambulance_dmg_bonnet_01`…) are not put on.
  - Clips do not move the bones a part's own rig brings (face, cloth), and the doors' opening is
    not exported (the rest pose is).
  - Rigid indices are one byte per vertex, or two where the gap to the next stream holds two (the
    stream's word does not say which; checked on the ambulance, whose wipers are bone 424).
- The GPU renderer is tested on Windows only (Vulkan, one NVIDIA card). The macOS (Metal)
  and Linux (Vulkan on X11) paths are written but have not been run: how the native view is
  made there and whether the mouse reaches the view through it are unverified. Wayland is
  not supported (X11 or XWayland is).
- D3D12 is not used: the wgpu-native build that ships with Silk.NET 2.23 crashed (access
  violation) compiling any shader for D3D12 on the test PC, so Windows uses Vulkan, and a
  Windows PC without Vulkan gets the software renderer.
- The GPU renderer lights models in linear light from sRGB colour maps; the software renderer
  and the Textures tab still show stored values, so the two renderers' midtones differ a little.
  Blended parts are not sorted by distance. GPU frame times are not measured; the readout
  gives frames per second and the render thread's CPU time.
- The map: the prop tint word is read as 0xAARRGGBB where its top byte is 0xFF, and tints only
  untextured parts (the far rungs' boxes); that byte order is a guess. Map files have names only
  where a name list knows them. Picking in 3D needs the GPU path; the software renderer has no
  map. Only Windows has run it.
- The map's look: the game's timecycle (XML in common.rpf, see `docs/format-notes.md`) keeps
  a physical atmosphere and tints per hour, not sky colours. "Game's sky colours" works the
  colours out from those (single scattering plus a rough fill for the higher orders); how
  bright the sky, sun and ambient are stays Angel9's, and the haze density too (what unit the
  timecycle's fog density is in is not known). Its noon horizon comes out a little teal, its
  night sky slate rather than blue. Water waves are made up (the game's water textures are not
  used). Lamp light is a CPU-built grid of up to 32 lamps per 16 m cell; lamps cast no
  shadows. Grass is drawn upright and untinted. Once in the app (not reproducible since),
  wgpu-native aborted (0xC0000409 at the same offset as a crash of a `main` build earlier the
  same day).
- Builds from before the renames kept this data in `%LOCALAPPDATA%\Edge9` (or `Rpf9`). The first start of
  the app or the command line moves that folder to `Angel9`, so the cache, name lists and recent
  files carry over. Help → About shows the folder in use.

## Build and run

Needs the .NET 10 SDK.

```
dotnet build
dotnet test
dotnet run -c Release --project src/Angel9.App
dotnet run -c Release --project src/Angel9.Cli -- <command>
```

Use `-c Release` on real archives: scanning is several times faster than in a debug build.

Packages for people without the SDK (self-contained: .NET is inside, nothing to install):

```
dotnet run packaging/package.cs -- win-x64 linux-x64 osx-arm64 osx-x64 [--installer]
```

- Writes `artifacts/Angel9-<version>-<platform>`: a `.zip` for Windows (about 52 MiB) and a
  `.tar.gz` for Linux (about 50 MiB), whose executables keep their executable bit. Native debug
  symbols are left out (they were half the size).
- There is no macOS package. For `osx-arm64` and `osx-x64` the script only checks that Angel9
  compiles: a framework-dependent build without the native launcher, which needs no macOS runtime
  or host pack, into `artifacts/<platform>/Angel9`. It then checks that each native library is in
  that output for the right processor: wgpu-native (the GPU renderer), OpenAL Soft (sound), Skia
  and HarfBuzz (drawing and text) and Avalonia's native host. Some of them are universal (arm64 +
  x86_64). Angel9 has never run on a Mac.
- Windows and Linux carry the same native libraries for their platform.
- A platform whose .NET runtime pack is not in the NuGet cache is downloaded by `dotnet` (about
  46 MB each); here the Windows and Linux ones were cached.
- `--installer` also builds a Windows installer, `artifacts/Angel9-<version>-win-x64-setup.exe`,
  from `packaging/Angel9.iss` with Inno Setup 6. It installs per user, without admin rights, into
  `%LOCALAPPDATA%\Programs\Angel9`, with a Start-menu entry, an optional desktop shortcut and an
  uninstaller (Settings → Apps). A newer Setup.exe updates an older install in place. Uninstalling
  asks whether to delete the data folder (scan cache, name lists, settings) as well; the default
  is to keep it, and a silent uninstall always keeps it. The script finds `ISCC.exe` through the
  `ISCC` variable, on `PATH`, or in Inno Setup's own install folders.
- Status: the Windows package runs (checked on the full game: GPU, characters). The Linux package
  has never been run, on Linux or in WSL: it is built, and that is all. There is no macOS
  package, and Angel9 has never run on a Mac.
- The installer (37.5 MiB, unsigned, so Windows SmartScreen warns about it) was checked once,
  silently, into a scratch folder: 238 files (123 MiB), the uninstall entry "Angel9" 0.1.0 and the
  Start-menu shortcut. The installed app opened the full game from its cache. Uninstalling asked
  first, then asked about the data folder (No is the default and was chosen), and removed the
  folder, the entry and the shortcut; the data folder stayed. The uninstaller's temporary copy
  (4.3 MB in `%TEMP%\is-…-uninstall.tmp`) was still there after it exited, perhaps because the
  test closed its last message without its OK button. Not tried: the wizard pages (the install
  was silent), deleting the data folder (Yes), updating over an older version, and Arm64.

Build tools that are not part of the repository:

- Inno Setup 6.7.4 (https://jrsoftware.org/isinfo.php), for the Windows installer only. Its
  licence is permissive: any use, including commercial use, is allowed as long as its copyright
  notices stay in place. Its site asks commercial users (more than USD 5,000 in revenue a year) to
  buy a licence and says this is not strictly required; non-commercial users are not asked. No
  Inno Setup file is in the repository. Setup.exe carries Inno Setup's setup and uninstall
  runtime, with its notice in the About box (see `THIRD-PARTY-NOTICES.md`).

Command line:

```
angel9 probe <file> [--json]
angel9 list <archive> [-q <filter>] [--limit <n>] [--json] [--rescan]
angel9 extract <archive> -o <folder> [-q <filter>] [--overwrite] [--rescan]
angel9 export <archive> -o <folder> [-q <filter>] [--models glb|fbx|obj] [--textures png|dds] [--overwrite] [--names <list>...]
angel9 export <archive|pool.ttpf> -o <folder> --queue [-q <filter>] [--parts] [--models glb|fbx|obj] [--textures png|dds]
angel9 export --area x0,y0,x1,y1 -g <game folder> -o <folder> [--all-lods] [--models glb|fbx|obj]
angel9 jobs [list | resume <id|all> | remove <id>]
angel9 diff <old game folder|snapshot> <new game folder|snapshot> [--deep] [--trust-dates] [--entries <n>] [--json]
angel9 snapshot <game folder> [-o <file.a9snap>] [--deep]
angel9 textures <archive|pool.ttpf> [-n <name>] [-o <folder> [--format png|dds]] [--json]
angel9 metadata <archive|file.psin|file.rbf> [-q <filter>] [-o <folder>] [--names <list>...]
angel9 models <archive> [-q <filter>] [-o <folder> [--format glb|fbx|obj] [--lod <n>] [--textures <archive|pool|folder>...]] [--names <list>...]
angel9 usage <archive|pool|folder>... [--users <name|key>...] [--details] [--save-names] [--names <list>...]
angel9 names [hash <name>... | find <hash>... | harvest <archive> [-o <list>]]
angel9 search <folder> [<words | 0xhash | x, y>...] [--limit <n>] [--bench]
angel9 cache [--clear]
angel9 world stats [-g <game folder>] [--rebuild] [--json]
angel9 world query [-g <game folder>] (--box x0,y0,x1,y1 | --archetype <name|0xhash>) [--lod hd,lod,slod1…] [--limit <n>]
angel9 world export [-g <game folder>] [--what entities|batches|instances|archetypes|maps] [--format csv|json] [--box x0,y0,x1,y1] [-o <file>]
angel9 world cache [--clear]
angel9 anims <archive> [-q <words>] [--clips] [--json]
angel9 bounds stats <archive> [--sample <n>]
angel9 bounds export <archive> -q <label|offset> -o <folder> [--glb] [--limit <n>]
angel9 navmesh stats <navmeshes.rpf> [--sample <n>]
angel9 navmesh export <navmeshes.rpf> -q <navmesh_x_y|offset> -o <folder> [--glb] [--limit <n>]
angel9 paths stats <levels.rpf>
angel9 paths export <levels.rpf> -o <file.obj|file.csv>
angel9 audio stats <audio.rpf>
angel9 audio check <audio.rpf> [--music] [--sample <n>]
angel9 audio export <audio.rpf> --offset <0xoffset> [--stream <id>] [--format wav|ogg|xma] -o <folder>
angel9 audio names <audio.rpf> [--stations] [--list]
angel9 audio xma <audio.rpf> [--sample <n>] [--wav <folder> --count <n>]
angel9 video stats <movies.rpf>
angel9 video check <movies.rpf> [--sample <n>] [--frames <n>] [--seeks <n>] [--offset <0xoffset>...]
angel9 video frames <movies.rpf> --offset <0xoffset> [--at <n>] [--count <n>] [--step <n>] -o <folder>
angel9 video audio <movies.rpf> --offset <0xoffset> [--track <n>] -o <file.wav>
angel9 script list <script.rpf|*_script.rpf> [--json]
angel9 script data <script.rpf> [-e <offset>] [-q <words>] [--positions] [-o <folder>] [--names <list>...] [--json]
angel9 script graph <script.rpf> [-r <root id|record>] [--depth <n>]
```

`angel9 script list` prints a script archive's nested archives (with how many files each header
lists, how many the scan found and how many are protected) and every protected file's offset and
size. `angel9 script data` summarises every script-data tree (nodes, attributes, places); `-e`
prints one as XML, `--positions` lists every place, and `-o` writes them all as XML.
`angel9 script graph` lists the object graph's record types and trees; `-r` prints one tree.

In the hex view: arrows, Page Up/Down, Home/End (with Ctrl for the whole data) move the
caret, Shift extends the selection, Ctrl+C copies it as hex, Ctrl+Shift+C as text, and
Ctrl+A selects everything. Copying is limited to 1 MiB.

`angel9 search D:\Game bench 01` searches the whole game as the app's search box does and prints
each group's best results; `--bench` times typical queries and reports the build time and size.

`angel9 usage D:\Game` reads every model in the game's archives (or takes them from the usage
cache) and reports, per pool folder, how many pool textures a model uses and how many it could
name. `--users <name or key>` lists the models that use a texture, `--details` counts the shader
parameters, and `--save-names` writes the names into the names folder for the other commands.

`angel9 export … --queue` runs the export as a job in the jobs folder the app's Jobs panel shows:
Ctrl+C pauses it, and `angel9 jobs resume <id>` (the start of the id is enough) carries on where it
stopped, after a crash too. `--parts` makes the one entry the filter keeps a dictionary job; a
`.ttpf` pool exports its textures (`-q` keeps names that contain the text). `--area` exports the
models of an area of the map, as the app's Export a map area… does, and needs the world cache
(`angel9 world stats` builds it). Checked on levels.rpf: the process used 1.3–1.5 GB of private
memory over the first 150 s, and after it was killed, `jobs resume` reported "4,524 of 524,615
already done; carrying on" and went on.

`angel9 diff <old> <new>` compares two versions (game folders or snapshots) and prints each
archive or pool that differs with its first differing entries (`--entries 0` for counts only,
`--json` for everything). The exit code is 0 for the same, 3 for different and 2 if something
could not be read. `angel9 snapshot <game folder>` saves a snapshot to compare with later.

In the model view: drag to orbit, right- or middle-drag to pan, use the wheel to zoom, and
double-click (or F, or Home) to frame the model again. W A S D fly, Q and E go down and up,
Shift flies faster, and while flying the wheel sets the speed and dragging looks around.
Switching the level of detail keeps the view. With a clip, Space plays or pauses it.

## Layout

| Path | What it holds |
|---|---|
| `src/Angel9.Core` | File access, zlib decoding, scanning and its cache, extraction, filtering, sorting, byte and text inspection, name hashing and name lists. No UI, no dependencies. |
| `src/Angel9.Formats` | Decoders for what is inside: resources, textures, metadata, models with their skeletons and skins, characters' wardrobes and putting characters and vehicles together (`Characters`), clip dictionaries and animations (`Animation`) with the clip catalogue and its cache, content names; the world index of map placements and its cache; collision bounds, navmesh tiles and the road graph (`Physics`, `Navigation`) with their catalogue and its cache; audio and video (`Media`: AWC containers, Opus decoding, WAV, Ogg Opus and XMA writing, the audio config and sound names, the Bink 2 decoder); PNG, DDS, OBJ, GLB and FBX writing (FBX read back too, `Models/Fbx`); batch export jobs (`Export/Jobs`); comparing game versions (`Compare`); the software model renderer. |
| `src/Angel9.Render` | The GPU renderer (WebGPU via wgpu-native, through Silk.NET): device, surfaces, texture upload, scenes of archetypes and instances, culling and levels of detail, memory budget and streaming, cameras, picking, the benchmark scene; CPU skinning, the animation player and the bones overlay. `World/` streams the world into a scene by its LOD windows (`WorldLodSelector`, `WorldStreamer`, `WorldModelLoader`) and draws the 2D map (`MapRaster`). `PhysicsOverlay` and `PhysicsMapRaster` draw collision, navmeshes and paths with it. No UI dependency. |
| `src/Angel9.App` | Desktop UI (Avalonia). `Controls/GpuViewport` hosts the GPU renderer in a native child window; `Controls/ModelViewport` is the Model tab's view, with the software renderer as fallback. `Views/MapView` and `Controls/MapCanvas` are the Map. `Views/MediaView` is the Media tab, and `Audio/AudioPlayer` plays sound through OpenAL Soft. |
| `src/Angel9.Cli` | Command-line front end (`angel9`). |
| `tests/Angel9.Tests` | Unit tests on synthetic data, including the app's view models. |
| `docs/format-notes.md` | What is known about the formats, and how sure we are. |
| `assets/branding` | The Angel9 logos. `make-app-assets.ps1` (Windows PowerShell) makes the app's icon and logo from them. |
| `packaging` | `package.cs`: self-contained packages per platform (run with `dotnet run`); `Angel9.iss`: the Windows installer (Inno Setup 6). |

## Ground rules

- No game files, keys or Rockstar code in this repository. Tests use synthetic data.
- Anything key-dependent is derived at runtime from the user's own copy of the game.
- A format fact counts as verified only once it has been checked against real files.

## Licence

MIT. See [LICENSE](../LICENSE). Some texture code is ported from OpenRPF9 (MIT); the BCPack
decoder is ported from bcpack-rs (MIT or Apache-2.0, used under MIT), whose entropy layer and
tables come from Microsoft's silicon-rans (MIT). The GPU renderer uses Silk.NET (MIT) and
ships wgpu-native (MIT or Apache-2.0) as a library. Opus is decoded with Concentus (BSD-style),
and sound plays through OpenAL Soft (LGPL-2.0-or-later, shipped as a separate, replaceable
library) via Silk.NET.OpenAL (MIT). The Bink 2 decoder is Angel9's own, written with
bink2-decoder (Apache-2.0) as the reference. See
[THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md).
