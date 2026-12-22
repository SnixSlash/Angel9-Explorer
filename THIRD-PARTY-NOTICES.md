# Third-party notices

## OpenRPF9

Parts of `src/Angel9.Formats/Textures` are ported from OpenRPF9
(https://github.com/shrewbrewsh/OpenRPF9): the BC6H and BC7 decoders and their partition
tables, the tiling patterns and mip layout, the texture dictionary record checks and the
`.ttpf` (RDS5/ETPF) reader; in `src/Angel9.Formats/Naming`, the rules for naming carved
files from their content; and from its `AwcTools.cs` (commit e14387c), the AWC header walk
(`src/Angel9.Core/Archives/StoredMedia.cs`, `src/Angel9.Formats/Media/AwcContainer.cs`) and the
Ogg Opus writer (`src/Angel9.Formats/Media/OggOpusWriter.cs`). Each ported file says so at the top.

```
MIT License

Copyright (c) 2026 ShrewBrew

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## bink2-decoder

The Bink 2 video and Bink Audio decoder in `src/Angel9.Formats/Media/Bink2` was written for
Angel9 with bink2-decoder (https://github.com/codingkoala/bink2-decoder, commit 2e709c2) as
its reference: the format descriptions in its `docs/SPEC.md`, `docs/AUDIO.md`,
`docs/TABLES.md` and `docs/INFERRED.md`, and its Rust sources to check details. The C# code
is Angel9's own, not a port. Carried over as data, being facts of the format: the Z-order of
blocks, the zigzag scan, the luma, chroma and inter quantiser matrices, the DC scale table and
the VLC codes of the integer variant (`Bink2Tables.cs`), and Bink Audio's run lengths and band
edge frequencies (`Bink2Audio.cs`). The colour conversion follows its measurements of RAD's
converter (BT.601, full range). The handling of frames that code no alpha plane (frame flag
0x80000, filled from the top byte of the frame flags) is Angel9's own finding on the game's
files and is not in bink2-decoder.

bink2-decoder is licensed under the Apache License 2.0, see
https://www.apache.org/licenses/LICENSE-2.0. Its licence file carries no copyright line of its
own.

## bcpack-rs

`src/Angel9.Formats/Textures/BcPack` is a port of bcpack-rs
(https://github.com/Ahmet-Dedeler/bcpack-rs, commit 7b2b421), which is licensed
"MIT OR Apache-2.0"; it is used here under the MIT license. Ported: the multi-lane rANS
decoder, the mode metadata, and the BC1, BC3/BC4/BC5 and BC7 block rebuilds, plus its
synthetic encoder in `tests/Angel9.Tests/BcPackEncoder.cs`. Included as data: its constant
tables (`Textures/BcPack/Data/*.json`) and test vectors (`tests/Angel9.Tests/BcPackVectors`).

About the tables, as bcpack-rs documents them:
- The BC1 preset window and quadrant codebook were fitted from retail data, and the window was corrected against the format's constant dictionary.
- The BC3, BC4, BC5 and BC7 tables were partly solved from retail data. The remaining values were filled from the format's constants as a reference decoder carries them; `bc4.json` names that decoder a GPL project.

bcpack-rs treats all of these as constants of the format, not as code. They are separate files, so they can be replaced or removed.

`Textures/BcPack/Bc6HRebuild.cs` is not a port. It was written for Angel9 from a description of
the BC6H block rules (facts only), as SixNG and rage-texture (GPL-3.0) and bcpack-gpu-sdk
(MIT/Apache-2.0) implement them. No code or table values were taken from any of them.

```
MIT License

Copyright (c) 2026 Ahmet Dedeler

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Microsoft silicon-rans

The rANS model tables in `src/Angel9.Formats/Textures/BcPack/RansTables.cs` come from
`mdu_minirans.v` in Microsoft's silicon-rans (https://github.com/microsoft/silicon-rans,
commit 2f6827d), as generated by bcpack-rs, and each lane of the decoder in `Rans.cs` is a port
of that file's `decoder` module.

```
MIT License

Copyright (c) Microsoft Corporation.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE
```

Facts about the formats (offsets, bit layouts) also come from rpf9-explorer and PercyStar,
re-implemented from their descriptions; no code from either is included.

## Map placement references

The map placement readers in `src/Angel9.Formats/World` were written from these descriptions;
no code or text from them is included, and every fact used was checked on the full install
(see `docs/format-notes.md`, Map placements):

- vice-lens, `docs/formats.md` (https://github.com/Librett0/vice-lens), MIT,
  Copyright (c) 2026 the Vice Lens contributors.
- 0x52504639, `docs/placement-resources.md` (https://github.com/SentinelInteractive/0x52504639),
  MIT, Copyright (c) 2026 SentinelInteractive.
- GTA6-Asset-Info, `formats/08-meta.md`, `09-placements.md` and `10-interiors.md`
  (https://github.com/Geeknasty/GTA6-Asset-Info), GPL-3.0: used for facts only (field
  offsets, struct names, reported counts and the LOD parent rule), as the project's rules require.

## Map explorer references

The Map (`src/Angel9.Render/World`, `src/Angel9.App/Views/MapView`) takes these facts and ideas
from vice-lens (https://github.com/Librett0/vice-lens, MIT, Copyright (c) 2026 the Vice Lens
contributors), its `docs/formats.md` and `crates/vice-lens/src/world.rs`, `map.rs` and
`view3d.rs`, read on 2026-11-27: the render bucket at shader `+0x39` and that only cut-out
shaders' alpha counts as coverage; that batch LOD rungs chain, each starting where the finer one
ends; that colour maps are sampled as sRGB; and the idea of a 2D map of every placement with a
3D world streamed by LOD windows. Angel9's code is its own: no code or text from vice-lens is
included, and the facts were checked on the full install (see `docs/format-notes.md`). The
GPL and unlicensed map viewers (SixNG, 6stars) were not consulted for this.

## Map look references (sky, water, lights)

The Map's sky, water and lights (`src/Angel9.Render/Rendering/SkyModel.cs`, `Shaders/Scene.wgsl`,
`src/Angel9.Formats/World/WorldLights.cs` and `WaterMap.cs`) take facts only, no code or text,
read on 2026-11-27:

- GTA6-Asset-Info, `formats/15-lights.md` (https://github.com/Geeknasty/GTA6-Asset-Info),
  GPL-3.0: that lights are light extensions on archetypes and entities with arrays of
  `CLightAttrDef`, the 24-bit hour mask, the far-light arrays in map files, and its light
  counts; its height map layout was used to check the water quads.
- SixNG (https://github.com/holdmysocks/SixNG), GPL-3.0: from its README, that the timecycle is
  XML in common.rpf with 13 samples and two regions, that lights and water exist, and that it
  puts the sun at 25.8° N at midsummer with the clock an hour ahead. Angel9's sun path uses the
  same latitude and season, checked against the timecycle's own sun hours.

Every fact Angel9 uses was found again in the game's own data and checked there (see
`docs/format-notes.md`, Lights, Water and Timecycle). The sky model, its colours and the water
shading are Angel9's own; 6stars (no licence) was not consulted.

The shadows, lamp light, bloom, grass, height map and the game's sky colours
(`SceneRenderer.Shadows.cs`, `.Lamps.cs`, `.Bloom.cs`, `Shaders/Post.wgsl`, `GameSky.cs`,
`src/Angel9.Formats/World/GrassReader.cs`, `HeightMap.cs`, `Timecycle.cs`) take no code from
anyone. The grass, height map, bone-light and timecycle facts were read from the game's own
files and schemas (see `docs/format-notes.md`). The techniques are the published ones, written
from the descriptions:

- the sky's single scattering through a Rayleigh, Mie and ozone atmosphere: E. Bruneton and
  F. Neyret, "Precomputed Atmospheric Scattering" (2008), and S. Hillaire, "A Scalable and
  Production Ready Sky and Atmosphere Rendering Technique" (2020), whose Earth constants the
  timecycle's match;
- the bloom's down and up filters: M. Bjørge, "Bandwidth-Efficient Rendering" (the dual
  filter, SIGGRAPH 2015);
- cascaded shadow maps and a world-space grid of light lists: the common practice.

## Skeleton, skinning and animation references

The skeleton, skin and animation readers (`src/Angel9.Formats/Models/Skeleton.cs`,
`SkeletonFinder.cs`, the skin streams in `GeometryDecoder.cs`, and `src/Angel9.Formats/Animation`)
were written from these descriptions; no code or text from them is included, and every fact
used was checked on the full install (see `docs/format-notes.md`, Skeletons, skins and normals,
and Animations):

- rage9-re, `docs/ANIM_FORMAT.md` and `src/anim.rs` (https://github.com/Ahmet-Dedeler/rage9-re,
  commit 30c6d21), MIT OR Apache-2.0, used here under the MIT licence, Copyright (c) 2026 rage9-re
  contributors: the clip dictionary, clip, animation and block layouts and the channel classes,
  including the 64-frame curves and their anchor check.
- vice-lens, `docs/formats.md` and `crates/rage/src/drawable.rs`, `anim.rs`
  (https://github.com/Librett0/vice-lens), MIT, Copyright (c) 2026 the Vice Lens contributors:
  the skeleton's bone records and inverse bind matrices, the blend index and weight streams,
  the bone palette (names, or a bit set on vehicles), and matching bones by name hash.
- Lineup (https://github.com/TheAirborneCoder/Lineup) and SixNG (https://github.com/holdmysocks/SixNG),
  GPL-3.0: facts only (that skeletons, skins and clips exist and roughly how many), as the
  project's rules require.

## Characters and vehicles

Putting characters and vehicles together (`src/Angel9.Formats/Characters`, the rigid blend
indices in `GeometryDecoder.cs`, `src/Angel9.App/ViewModels/ModelPreviewViewModel.Assembly.cs`)
was worked out on the full install: the wardrobe metadata's layout, which no other tool describes
in a form used here, comes from what its values do (see `docs/format-notes.md`, Characters and
vehicles). No code or text from other tools is included.

- vice-lens, `docs/formats.md` (https://github.com/Librett0/vice-lens), MIT, Copyright (c) 2026
  the Vice Lens contributors: the rigid blend index format 0 (one bone per vertex), checked here
  and found to be one or two bytes; the idea of vehicle doors and wheels on bones.
- SixNG (GPL-3.0-only), Lineup (GPL-3.0-or-later), OpenSix (OpenSix Noncommercial),
  Percy6Stars (PercyStar non-commercial licence) and rpf9-explorer (no licence): the idea that
  characters, outfits and vehicles can be put together from their parts; idea only, as the
  project's rules require.
- SixNG (https://github.com/holdmysocks/SixNG, GPL-3.0-only, read at c6819d17, 2026-12-01) and
  Percy6Stars (https://github.com/Ahmet-Dedeler/Percy6Stars, PercyStar non-commercial licence,
  read at c5e7004e): facts only, as the project's rules require, for the grooms
  (`src/Angel9.Formats/Characters/Groom.cs`): the family byte and key, the root struct's fields,
  the graphics section tables and counts, the points as half floats, root triangles, per-guide
  bones and weights, the piece table and that piece ids are file-name keys; and from SixNG the
  mover track names, the head identity deltas and that faces are driven by compute networks.
  Each fact used was checked on the full install (`docs/format-notes.md`, Characters and
  vehicles); no code or text from either is included, and the ribbons are Angel9's own.

## Script archive references

The script archive readers (`src/Angel9.Formats/Scripts`) were written from these descriptions;
no code or text from them is included, and every fact used was checked on the full install (see
`docs/format-notes.md`, Scripts):

- rage9-re, `docs/SCRIPT_FORMAT.md` (https://github.com/Ahmet-Dedeler/rage9-re, commit 30c6d21),
  MIT OR Apache-2.0, used here under the MIT licence, Copyright (c) 2026 rage9-re contributors:
  the nested archives of script.rpf, the script-data tree (its root record's five arrays, the
  node and attribute records and the value kinds), and the object graph (its offset table, array
  records and tagged pointers).
- rage-tools-vi, `docs/data/script-schema.md` and `docs/reference/executable.md`
  (https://github.com/lynxnathan/rage-tools-vi, commit 490358e), MIT, Copyright (c) 2026
  rage-tools-vi contributors: that the script-data rows hold placements (heading and position),
  and that the compiled scripts' container is not in a plaintext part of the archives.
- SixNG, `crates/sixng-core/src/scriptcode.rs` and `gamecipher.rs`
  (https://github.com/holdmysocks/SixNG, commit 2551065), GPL-3.0-only: facts only, as the
  project's rules require: that the compiled scripts are resources in the archives' protected
  (encrypted) part, read with the game's own keys and stream cipher, and that their instructions
  are stored transformed. Angel9 does not decrypt them.

## Global search and navigation ideas

The search box, history and Related panel (`src/Angel9.Formats/Search`,
`src/Angel9.App/ViewModels/Search`, `src/Angel9.App/Views/SearchPalette`, `NavigationBar` and
`RelatedPanel`) take only ideas from other tools, as listed in the project's tool survey: no code,
text or data from them was read or included, and the index is Angel9's own.

- vice-lens (https://github.com/Librett0/vice-lens), MIT, Copyright (c) 2026 the Vice Lens
  contributors: a Ctrl+K search box, jumping to map coordinates, and finding every use of a model.
- OpenVI (https://github.com/TheoBIET/OpenVI), GPL-3.0-only: the idea of one full-text search
  over the game; idea only, as the project's rules require.
- Percy6Stars (https://github.com/Ahmet-Dedeler/Percy6Stars), PercyStar non-commercial licence:
  the idea of a panel of related items; idea only.

## Collision, navmesh and road references

The collision, navmesh and road graph readers (`src/Angel9.Formats/Physics`,
`src/Angel9.Formats/Navigation`) were written from these descriptions. No code or text from them
is included, and every fact used was checked on the full install (see `docs/format-notes.md`,
Collisions, Navmeshes, Roads and Ray-tracing BVHs):

- GTA6-Asset-Info, `formats/13-collision.md`, `14-navmesh.md`, `16-roads.md` and `17-other.md`
  (https://github.com/Geeknasty/GTA6-Asset-Info), GPL-3.0: used for facts only, as the project's
  rules require. The facts are:
  - the bound, BVH and polygon layouts;
  - the surface id formula, and 33 material names (`DEFAULT` and the `TERRAIN_*` materials,
    `src/Angel9.Formats/Physics/SurfaceNameFacts.cs`), each kept because its id is one the game's
    collision uses;
  - the navmesh header and list layout;
  - the road graph's struct hashes, counts and node flag names;
  - that the `*_bvh4` archives are ray-tracing structures.
- vice-lens, `docs/formats.md` (https://github.com/Librett0/vice-lens), MIT, Copyright (c) 2026 the
  Vice Lens contributors: that navmeshes are 128 m tiles in world coordinates, and that polygon
  flags mark roads, pavement, water and interiors.
- 0x52504639, `docs/coverage.md` and `docs/content-inventory.md`
  (https://github.com/SentinelInteractive/0x52504639), MIT, Copyright (c) 2026 SentinelInteractive:
  the counts of bound and navmesh slots, used as a check.

SixNG, 6to5m, OpenSix and PercyStar were not consulted for this.

## Silk.NET and wgpu-native (packages used by the GPU renderer)

`src/Angel9.Render` calls WebGPU through these NuGet packages, which are not copied into this
repository but are restored at build time and ship with the app:

- Silk.NET.WebGPU, Silk.NET.WebGPU.Extensions.WGPU, Silk.NET.WebGPU.Native.WGPU and
  Silk.NET.Core 2.23.0 (https://github.com/dotnet/Silk.NET): MIT licence, copyright .NET
  Foundation and Contributors. Their dependencies Microsoft.Extensions.DependencyModel and
  Microsoft.DotNet.PlatformAbstractions are MIT-licensed by Microsoft.
- Silk.NET.WebGPU.Native.WGPU carries the `wgpu_native` library (https://github.com/gfx-rs/wgpu-native),
  which is licensed under MIT or Apache-2.0, copyright the gfx-rs developers.

No code from these projects is copied into Angel9; their licences apply to the libraries as
distributed.

## Concentus (Opus decoding)

`src/Angel9.Formats/Media` decodes Opus with the Concentus 2.2.3 NuGet package
(https://github.com/lostromb/concentus), a C# port of the Opus reference library. It is not
copied into this repository; it is restored at build time and ships with the app and the
command line. Its licence, as the package carries it:

```
Copyright (c) by various holding parties, including (but not limited to): 
Skype Limited, Xiph.Org Foundation, CSIRO, Microsoft Corporation,
Jean-Marc Valin, Gregory Maxwell, Mark Borgerding, Timothy B. Terriberry,
Logan Stromberg. All rights are reserved by their respective holders.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

* Redistributions of source code must retain the above copyright notice, this
  list of conditions and the following disclaimer.

* Redistributions in binary form must reproduce the above copyright notice,
  this list of conditions and the following disclaimer in the documentation
  and/or other materials provided with the distribution.

* Neither the name of Internet Society, IETF or IETF Trust, nor the
   names of specific contributors, may be used to endorse or promote
   products derived from this software without specific prior written
   permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## OpenAL Soft and Silk.NET.OpenAL (sound output in the app)

`src/Angel9.App/Audio/AudioPlayer.cs` plays sound through OpenAL Soft
(https://github.com/kcat/openal-soft), called through Silk.NET.OpenAL 2.23.0 (MIT licence,
copyright .NET Foundation and Contributors). The native library comes from the
Silk.NET.OpenAL.Soft.Native 1.23.1 package, which ships OpenAL Soft builds for Windows
(`soft_oal.dll`), Linux (`libopenal.so`) and macOS (`libopenal.dylib`). OpenAL Soft is licensed
under the GNU Library General Public License, version 2 or later (LGPL-2.0-or-later). Angel9 only
loads it as a separate shared library at run time and does not modify it: it can be replaced by
any other OpenAL Soft build of a compatible version. Its source code is available from the
address above.

## Audio naming references

How `src/Angel9.Formats/Media/AudioNames.cs` and `AudioConfig.cs` find names follows two
MIT-licensed tools; no code was copied, the layouts and rules were checked on the game:

- GTA-VI-RadioSimulator (https://github.com/CherryXIV/GTA-VI-RadioSimulator, commit a75cf4d,
  MIT, copyright (c) 2026 CherryXIV): station names and song titles from the text tables, the
  song table keys `<n>s` and `<n>a`, TRACKID markers in chunk 0xBD, the radio track categories.
- AWC_from_RPF9_Extractor (https://github.com/Albotterin/AWC_from_RPF9_Extractor, commit e990f2a,
  MIT, copyright (c) 2026 Albotterin): the layout of the audio metadata files, the station,
  track list, track, title and artist objects, the sound wrapper and simple sound, three category
  hashes and the stream-name pattern of the talk shows (as facts).

Both are under the MIT licence, whose text is given in the OpenRPF9 section above.

## XMA2 decoding (FFmpeg and vgmstream as references)

The XMA2 decoder in `src/Angel9.Formats/Media/Xma` is Angel9's own, written from facts of the
format. FFmpeg's XMA and WMA Pro code (`libavcodec/wmaprodec.c` and the XMA parts of libavcodec;
LGPL-2.1-or-later) was read to understand the format, not ported: the code, its structure and its
comments are Angel9's own.

The format's constant tables in `src/Angel9.Formats/Media/Xma/XmaTables.cs` are carried over as
data, as constants of the format (the same footing as BCPack's tables above). They come from
FFmpeg's `libavcodec/wmaprodata.h` (tag n4.3, LGPL-2.1-or-later; Copyright (c) 2007 Baptiste
Coudurier, Benjamin Larsson, Ulion; Copyright (c) 2008–2009 Sascha Sommer): critical_freq,
scale_huffcodes/scale_huffbits, scale_rl_huffcodes/scale_rl_huffbits, scale_rl_run,
scale_rl_level, coef0_huffcodes/coef0_huffbits, coef1_huffcodes/coef1_huffbits, coef0_run,
coef0_level, coef1_run, coef1_level, vec4_huffcodes/vec4_huffbits, vec2_huffcodes/vec2_huffbits,
vec1_huffcodes/vec1_huffbits, symbol_to_vec4 and symbol_to_vec2. The only public copies of these
tables are in FFmpeg (LGPL) and in Microsoft's own code. They are a separate file, so they can be
replaced or removed.

vgmstream (https://github.com/vgmstream/vgmstream, `src/coding/coding_utils.c`, ISC-style licence,
commit 97f1b85a) was read for the XMA sample-count convention only; no code was used.

FFmpeg 9.1 (the FFmpeg-Builds n9.1 win64 LGPL shared build) was run once, on the development
machine only, to decode the game's XMA2 streams as a reference to compare against. It is not part
of this repository, the build or the app.

## FBX export references

`src/Angel9.Formats/Models/Fbx` writes and reads binary FBX with Angel9's own code; no FBX SDK
or library is used. The layout is taken as facts from:

- "FBX binary file format specification" by Blender's developers
  (https://code.blender.org/2013/08/fbx-binary-file-format-specification/): the header, the
  record layout (32-bit offsets before 7.5, 64-bit from 7.5), the value types and zlib-packed
  arrays, and the null record that ends a list.
- Blender's FBX add-on (`io_scene_fbx`, GPL-2.0-or-later): facts only, no code. The fixed
  `FileId`, `CreationTime` and footer bytes it writes so that Autodesk's reader accepts a file,
  which records end with a null record, how objects, connections, skins, clusters, the bind
  pose and animation curves are laid out, and the key flags for linear keys.

## Batch export and version comparison ideas

The export queue (`src/Angel9.Formats/Export/Jobs`, the app's Jobs panel, `angel9 export
--queue` and `angel9 jobs`) and the version comparison (`src/Angel9.Formats/Compare`, the Compare
window, `angel9 diff` and `angel9 snapshot`) take only ideas from other tools, as listed in the
project's tool survey; no code, text or data from them was read or included:

- SixNG (https://github.com/holdmysocks/SixNG), GPL-3.0-only: the idea of a job queue and of
  export runs that resume from checkpoints; idea only, as the project's rules require.
- forge9 (https://github.com/nineforge0/forge9), MIT: the idea of a `diff` command between two
  versions with exit codes that say whether they differ. Its MIT licence text is the one given
  in the OpenRPF9 section above.

## xxHash

`src/Angel9.Core/Hashing/XxHash64.cs` implements XXH64 from its specification
(https://github.com/Cyan4973/xxHash/blob/dev/doc/xxhash_spec.md); no code was copied. xxHash is
by Yann Collet and its reference library is under the BSD 2-Clause licence.

## Inno Setup (build tool for the Windows installer)

`packaging/Angel9.iss` is compiled with Inno Setup 6.7.4 (https://jrsoftware.org/isinfo.php) into
the Windows installer. No Inno Setup file is in this repository. A Setup.exe built this way
contains Inno Setup's setup and uninstall runtime, which keeps its copyright notice and web
address (Setup's About box). The installer was made with Inno Setup.

```
Inno Setup License
==================

Except where otherwise noted, all of the documentation and software included in the Inno
Setup package is copyrighted by Jordan Russell.

Copyright (C) 1997-2026 Jordan Russell. All rights reserved.
Portions Copyright (C) 2000-2026 Martijn Laan. All rights reserved.

This software is provided "as-is," without any express or implied warranty. In no event shall
the author be held liable for any damages arising from the use of this software.

Permission is granted to anyone to use this software for any purpose, including commercial
applications, and to alter and redistribute it, provided that the following conditions are met:

1. All redistributions of source code files must retain all copyright notices that are currently
   in place, and this list of conditions without modification.

2. All redistributions in binary form must retain all occurrences of the above copyright notice
   and web site addresses that are currently in place (for example, in the About boxes).

3. The origin of this software must not be misrepresented; you must not claim that you wrote
   the original software. If you use this software to distribute a product, an acknowledgment
   in the product documentation would be appreciated but is not required.

4. Modified versions in source or binary form must be plainly marked as such, and must not
   be misrepresented as being the original software.
```

The Inno Setup site asks commercial users (more than USD 5,000 in revenue a year) to buy a
commercial licence and says this is not strictly required; it does not ask non-commercial users.
