# Format notes

Working notes, not a spec. Facts are *reported* (read from the source of other tools in
November 2026, all of which appear to target the Xbox Series build) unless the section
below marks them as checked against real files.

## Checked against real files

On 2026-11-26 Angel9 was run against part of a real game install. It was 61 files and 83 GB,
incomplete: most files were 70–90% zeros, many lacked their first block, some were cut short.

**Confirmed** (the reported facts work on real data):

- **Carving:** zlib streams on 16-byte boundaries, 64 KiB chunks, and a resource's blocks following one another.
- **Resource assembly:** the root and page map (`+8`/`+9` block counts), and flat `0x50000000`/`0x60000000` pointers.
- **Texture pools:**
  - the RDS5 chunk table (file offsets in 256-byte units), and the ETPF records and asset keys;
  - 4 KiB tiling for BC1, BC4, BC7 and RGBA8, checked by eye on font atlases and normal maps.
- **Drawables and drawable dictionaries**, decoded and checked by eye on buildings:
  - in one archive, 812 of 828 drawables decoded (9 million triangles), none reaching far outside their stated bounds; in another, 131 of 133;
  - the ones that failed point at data that install did not have;
  - confirmed parts: LOD groups, models and geometries; packed positions with their axis order, Z-up; meshlet triangles, texture coordinates.
- **Material texture references:** asset keys find textures in `.ttpf` pools, mapped correctly onto the geometry.
- **PSIN metadata:** all 1,751 files in one archive decode, and every checksum matches.
- **0DRP v122 metadata resources** decode: 10,693 in one archive. **Text tables** decode too: 1,681, readable dialogue.

**Learnt** (new, from the real files):

- **Resource start and extent:** items are separated by at least 16 bytes (the 16-byte prefix plus padding), while one resource's blocks follow each other within 15 bytes.
  - Large resources start 16 bytes after a 4 KiB boundary. Small ones (0DRP metadata, the `*_bvh4` resources) start at any 16-byte boundary: 1,387 in one archive, and every one tried assembled.
  - Blocks inside a resource can begin like a root (zero u64, then a pointer). Folding each resource's blocks into its first entry (`ResourceFolding`) removes them, so every resource entry left is a root.
  - The "within 15 bytes" rule gave the page map's block count for 99% of resources: 16,189 of 16,345 in one archive, and 61,399 of 61,524 in another. Most of the rest have blocks missing from the incomplete install. In 4 cases one extra stream followed.
- **Names past the first block:** a model's drawable names often lie past its first block. Reading the whole system part named all 267 models in one archive that the first block had not named, in 0.2 s.
- **Textures:**
  - Most textures live in `.ttpf` pools: one archive of about 18,300 resources held no texture dictionary at all.
  - A pack keeps its pools in `pack/<name>/data/ttdb/<category>/`, and the shared ones are in `data/ttdb/<category>/` at the game root.
  - Pack XML names a `ttdb/globalduplicates` file of type `TILED_TEXTURE_DUPE_FILE`, which has not been seen yet.
  - BCPack chunks are common in pools (codecs 1, 3, 4, 5, 6 and 7 seen). All 7,352 that were fully present decoded: BC1 6,938, BC3 3, BC5 48, BC7 363. Each of the 101 that failed has zeros where data has not arrived. Pools also hold arrays, cubes and volumes.
- **Look-alike resources:** some small resources (in the `*_bvh4` archives) have a root that passes the texture dictionary header test, so the first record must be whole and plausible.
- **0DRP blocks:** a 0DRP block's data pointer may point into the graphics part (`0x60000000…`). 861 resources in one archive do this.
- **XML:** XML entries start with a UTF-8 byte order mark.
- **Other content:** one archive's data is near-random (7.9 bits per byte) with no zlib streams. It is either encrypted or uses another compression, so carving finds nothing there.

### The full install (2026-11-27)

A complete install: 209 GB, 22 archives and 57 pools, every file whole with its header.

- **Carving:** about 1.2 million entries in all.
  - levels.rpf (72.6 GB): 524,615 entries in 625 s.
  - core_bvh4.rpf (7.9 GB): 293,943 entries in 241 s.
  - story000.rpf (19.1 GB): 95,406 entries.
  - The incomplete install had given only 20,445 for story000.
- **Not zlib:**
  - movies.rpf and audio.rpf hold uncompressed media, which is now found (see Audio and video).
  - shaders.rpf (393 MB) yields one entry, so its contents are neither zlib nor known media; not looked into yet.
- **Pools:** 357,115 textures; every pool opens.
  - Shapes: 356,418 flat textures, 567 cubes, 127 arrays and 3 volumes.
  - **Census of every texture (2026-11-27).** Each texture's top level was decoded: for arrays and cubes the last slice or face, so the whole layout is covered.
    - Pools: 357,017 of 357,115 decode (99.97%), including all 567 cubes (96 of them BC6H) and all volumes.
    - The 98 that do not are flat BC6H textures whose top level lies in BCPack BC6H chunks. 268 such chunks touch 134 textures in all; the others have only smaller levels there.
    - Dictionaries: all 6,738 textures of the 2,603 texture dictionaries decode (textures.rpf 1,356 dictionaries, levels 1,009, core_restofworld 145, data 75, shared_minigame000 18). That includes 120 volumes and one cube array.
    - The census took 36 minutes on 16 threads.
  - Pool chunks by codec: 918,223 zlib (49.5 GB), 102,725 BCPack BC1 (11.2 GB), 5,167 BC7 (1.15 GB), 333 BC5, 268 BC6H, 77 BC4, 35 BC3, 5 stored.
  - In samples of each other BCPack format (100 chunks each, all of BC3 and BC4: 5.5 million blocks), no block depends on a table value the decoder lacks. BC1's tables are fitted values (bcpack-rs), so BC1 blocks are close, not proven exact.
- **Arrays in pools are stored level by level, not slice by slice:** each block of the
  one-slice layout (the tail tile, then each larger level) holds that block for every slice
  before the next block. Checked on all 126 arrays with mips: each slice's mip 0 halved matches
  its stored mip 1 at a median of 46 dB, against 31 dB for a flat colour. Reading them slice
  after slice instead failed even on slice 0.
- **Volumes** are one allocation in volume tiling: neighbouring slices match at a median of
  33 dB, against 16 dB for a flat colour.
- **Texture dictionaries:** textures.rpf holds 1,356 dictionaries (UI, effects, overlays). All
  5,725 dictionary textures in the archives checked decode at the top level, 18 of them only
  since the fix below. Arrays in dictionaries are stored slice by slice, as reported: 62 slices matched
  at a median of 47.7 dB against 15 dB for a flat colour. The level-by-level layout of pools
  scored worse there.
- **Blocks past the page map's count:** 14 resources have one more zlib stream than their page
  map counts, each after a block of exactly 32 MiB (in texture dictionaries) or 8 MiB (bvh4).
  The extra stream continues the part: four overlay textures were in a 16 KiB one, and three
  2048×1024 photo-mode overlays in a 6 MiB one. The scan already folds such streams into the
  resource, and assembly now reads all of the entry's blocks.
- **0DRP with a block that is not zlib:** 1,160 0DRP metadata resources in packs.rpf count two
  system blocks, but only the first is a zlib stream. What follows it (36–57 KB) starts with a
  small table of u32s and is otherwise high-entropy. *Update (later the same day):* it is the
  second system block, stored uncompressed, and it fills the gap up to the next zlib stream (see
  Map placements → Storage quirks). Read that way, all 1,160 decode, with 65 in story000, 4 in
  shared_minigame000 and 334 in levels. The block tables of these resources never point into it;
  in 4 of the packs.rpf ones the schema does, and those had failed before. What the rest of the
  block holds is not known. Separately, 81 metadata resources in shared_minigame000 and 230 in
  story000 store their graphics part uncompressed and failed before; they decode now too.
- **Pool texture names:** pools store only an asset key per texture. 953,000 candidate names
  harvested from five archives (textures, data, packs, core_restofworld, shared_minigame000)
  named 3,503 of 357,115 pool textures (1%). They covered 81% of the graphics pool and 27% of
  the UI pools, and none of the others: most texture names are not stored as text in those archives.
- **Material texture references (2026-11-27, every model of the game):** 351,351 drawables in
  six archives (levels 316,380, packs 22,109, story000 7,461, data 3,166 and two small packs) fill
  11.4 million texture slots, 10.2 million once each texture counts once per drawable. Not one
  keeps the name as text: every slot is the keyed descriptor, with the asset key and the joaat
  of the name. They use 418,820 distinct textures. Reading the system part of all 272,000
  model and texture dictionary resources takes 64 s on 23 threads (NVMe); the cache reloads it in 1.6 s.
- **Used by:** 296,934 of the 357,115 pool textures (83%) are used by some model. All of maps
  and interiors, 97% of terrain and 95% of props are; 24% of peds, 9% of vehicles, and none of
  ui, lighting or graphics. Peds, vehicles and UI must be referred to some other way (not looked at yet).
- **Names from the models:** texture names are mostly a model's name, or a run of its words,
  plus a suffix: `tw4_27_house_14_lod` uses `tw4_27_house_14_lod_ab`, `…_nm`, `…_ma`. Trying every
  run of words of every drawable name with 32 suffixes, and keeping a guess only when both stored
  hashes match it (96 bits), names 71,367 textures in 3 s. Found by trying every one- and
  two-character suffix: `_ab` colour (20,363), `_nm` normal (19,782), `_ma` (19,267), `_mb`
  (8,189), `_em` emissive (979), then `_slod`, `_lod`, `_id`, `_batchlod` and numbered variants.
  `_ab` fills `diffusetex`, `_nm` `bumptex`, `_ma` `speculartex`, `_mb` the unnamed parameter
  `0xFFB38CD5` (or `0x739E3D0D`).

  | Pool folder | Textures | Used by a model | Named |
  |---|---:|---:|---:|
  | data/ttdb/maps (8 pools) | 140,727 | 100% | 46,819 (33.3%) |
  | data/ttdb/terrain (10) | 76,688 | 97.2% | 4,403 (5.7%) |
  | data/ttdb/props (5) | 46,207 | 94.7% | 15,762 (34.1%) |
  | data/ttdb/peds (9) | 38,988 | 24.0% | 0 |
  | data/ttdb/interiors (4) | 20,860 | 100% | 1,115 (5.3%) |
  | data/ttdb/vehicles (3) | 11,166 | 9.2% | 14 (0.1%) |
  | data/ttdb/ui (2) | 10,014 | 0% | 65 (0.6%) |
  | data/ttdb/weapons (2) | 4,018 | 56.1% | 652 (16.2%) |
  | data/ttdb/vfx, lighting, graphics (3) | 3,793 | 6.4% | 118 (3.1%) |
  | pack/*/data/ttdb (11 pools) | 4,654 | 89.0% | 662 (14.2%) |
  | **All 57 pools** | **357,115** | **83.1%** | **69,610 (19.5%)** |

  Named: 69,439 by guesses, 171 by textures of the same name that dictionaries and models embed.
  No name list was loaded. The game's own strings (the 1% above) were not added to these figures.
- **Community name lists (2026-11-27):** gta6-hash-database (commit ce689cc, 16 TSV files,
  1,357,880 joaat hashes) and GTA6-StringsDatabase (commit 4f50636, `ArchiveItems.txt`, 581,924
  lines), both MIT, together 1,153,887 distinct names. They name 1,222 pool textures, 934 of
  them not named by the models: graphics 781 of 912, ui 120, interiors 15, maps 75 (mostly the
  same as the guesses). All sources together: 70,544 of 357,115 (19.8%). Taking every run of
  words of every list name as a stem for the same suffixes, checked against the pools' 64-bit
  keys, found 32,982 textures but only 186 new ones. For metadata they matter far more:
  decoding data.rpf's 19,312 metadata files, element names left as `hash_XXXXXXXX` fell from
  5,121,013 to 1,884,793, and distinct unnamed hashes from 9,595 to 4,069.
- **Pools hold textures and nothing else:** measured over all 57 pools (62.2 GB).
  - Chunk data is 61.92 GB, and the chunk and texture tables 19 MB. The zero padding that ends chunks
    on 256-byte boundaries is 266 MB.
  - Every mapped byte of virtual space is in a texture's allocation. Each flat texture, array
    and volume fills its allocation exactly. The only room left over is in the 477 larger cubes (153 MB, non-zero).
  - No texture in the full install points to another pool file. The 8 maps files are 8 separate pools.
  - Not worked out: between the ETPF table and the first chunk are exactly 32 bytes per texture
    (11.6 MB in all), and the ETPF area holds about 10 bytes per texture more than records and keys (2.5 MB).
    Both look random (8.0 bits per byte), perhaps a hash per texture.
- **Media found:** 515 Bink 2 videos in movies.rpf and 7,160 AWC containers in audio.rpf.
  story000.rpf also holds 63,861 AWC containers and 264 videos, and the other packs hold more.
- **Cubes in pools are a chain of copies (2026-11-27).** All 567 are single cubes (six faces) in
  4 KiB tiles. The record's "tail" count is the levels in AMD's mip tail, and its "streamed"
  count s is the levels above them; for cubes the mode field is 18 + 2s.
  - A cube is stored as s + 1 copies of itself, smallest first:
    - first a copy at size W >> s with only the tail levels;
    - then one copy per streamed level, each twice the size with one more level;
    - the full cube is last.
  - Each copy holds its six faces one after another, each laid out as a one-slice texture
    (the tail tile, then the larger levels), in Direct3D order +X, −X, +Y, −Y, +Z, −Z.
  - A copy whose faces' top level is 16 KiB or more is padded to a whole number of 64 KiB.
  - Example, a 256×256 BC7 cube (s = 3, 210 tiles): copies at tiles 0 (32×32), 6 (64×64),
    18 (128×128, then 12 zero tiles) and 66 (256×256, then 12 zero tiles).
  - Checked on all 567:
    - the copies fill each allocation exactly, except for 21 single-level 128×128 cubes, where only the last copy's padding differs;
    - each face's mip 0 halved matches its mip 1 at a median of 47.5 dB;
    - neighbouring faces meet at their edges with a median error of 3.4 levels per channel, against 26 with ±X, ±Y, ±Z swapped. The Direct3D order is best for 477 cubes.
  - The rest are the fake-interior cubes of the maps pools (rooms: +Z ceiling, −Z floor,
    walls around). Their faces are clean pictures that do not join at the edges in Direct3D
    orientation, which a parallax-interior shader would not need.
  - Earlier notes said only 6 cubes had room for exactly six faces. That counted the full
    cube alone; the 90 cubes without streamed levels have exactly that.
- **Uncompressed tiling is AMD's, for every element size (2026-11-27).** PercyStar's different
  bit orders (1-byte elements; 4-byte elements in 4 KiB tiles) are wrong. Each texture's mip 0
  halved against its stored mip 1, median:

  | Format, tiles | AMD | PercyStar | flat colour |
  |---|---:|---:|---:|
  | A8, 4 KiB (81) | 58.2 dB | 9.9 dB | 11.6 dB |
  | A8, 64 KiB (15) | 54.2 dB | 15.4 dB | 13.5 dB |
  | R8, 4 KiB (1) / 64 KiB (6) | 55.3 / 61.1 dB | 14.1 / 14.7 dB | 15.0 / 14.6 dB |
  | RGBA8, 4 KiB (3) | 67.5 dB | 31.4 dB | 28.5 dB |
  | BGRA8, 4 KiB (3) | 46.1 dB | 29.4 dB | 30.7 dB |

  The 2-, 8- and 16-byte patterns, and 4-byte ones in 64 KiB tiles, are the same in both.
- **The "striped" RGBA8 images in the graphics pool are per-frame colour tables for videos.**
  The 767 single-level RGBA8 textures (16×8 to 128×128) of `data/ttdb/graphics` are named after
  the TV shows, adverts, news and PSA videos (`show_*`, `ad_*`, `news_*`, `psa_*`, `tl_intro_bink`).
  - Each holds one colour per video frame, alpha 239, frame f at (f mod width, f div width), and zeros after the last frame. Stripes and cuts are the real content.
  - With AMD's order, the zeros of all 756 that have any form one run at the end in row order; with PercyStar's they are scattered in 708.
  - The number of frames, read up to the first zero, equals a movies.rpf video's frame count for 565 of 767 (87 more within two frames). Chance would give about a dozen.
- **BCPack BC6H: blocks rebuilt, presets unknown (2026-11-27).** 268 chunks (71 MB packed,
  5.2 million blocks) touch 134 BC6H textures, mostly in the lighting and maps pools.
  - Angel9 rebuilds their blocks (see Textures → BCPack).
  - On blocks whose indices depend on no unknown preset there are 2,433,955 anchor reads, and none has its top bit set. Valid streams never set it, and SixNG reports the same count, so the lane map, the references and the index rules check out.
  - The endpoint presets are unknown, so only 6.5% of blocks have endpoints that are known exactly (29.9% for indices). No chunk is exact throughout; 264 of 268 have under 10% of their blocks exact.
  - 226 endpoint preset slots and 251 index preset slots are referenced.
  - SF16 textures are packed this way too: the lighting pool's #106 and #129 are examples.
  - BC6H BCPack levels therefore stay unshown, with that reason. The Textures tab then shows the
    largest level that decodes, since the smaller levels usually lie in plain chunks.

- **Map placements:** read in full; the published counts of map files, entities, prop and grass
  batches and instances, and archetypes are reproduced. Two storage quirks of 0DRP resources
  were found on the way, and two reported facts did not hold (instance matrices, instance
  translations). See Map placements, at the end.
- **Grass instances, the height map, bone lights and the timecycle's atmosphere** (2026-12-01):
  grass instances read and placed on the terrain, the MHIU height map's layout and orientation,
  the bone a light hangs on (a bone-name hash), and the timecycle's sky constants. See Map
  placements (grass), Height map, Lights and Timecycle.
- **Skeletons, skins, normals and clips:** every skeleton of data.rpf and packs.rpf reads, with
  rest poses that match the stored inverse binds; normals, blend weights and bone palettes are
  worked out; 191,017 of 191,042 animations in anim.rpf's 52,923 clip dictionaries decode, with
  every curve's anchor check passing. See Models → Skeletons, skins and normals, and Animations.

**Not seen in the incomplete install** (the full install is being checked for these):

- embedded texture dictionaries that hold anything (fragments and skeletons are now covered, above);
- normal maps that are fully present, so their DirectX-style green is still unconfirmed;
- RBF0.

The incomplete install held map tiles, buildings, metadata and scripts, not vehicles or characters.

Sources: **R** = breadbbbb/rpf9-explorer, **P** = rpatty-dev/PercyStar,
**O** = shrewbrewsh/OpenRPF9. More sources agreeing means more confidence, although
they may have copied from each other.

All integers are little-endian unless noted.

## Archive container

| Offset | Type | Meaning | Sources |
|---|---|---|---|
| 0x00 | char[4] | Magic, the bytes `9FPR` | R P O |
| 0x04 | u32 | End of the header and index region; payload starts here | R P |
| 0x0C | u32 | Length of a names block | P |
| 0x24 | u32 | Entry count | P |
| 0x40… | | Encrypted index. Cipher and layout are not in any public code | R P O (prose only) |

- Entry names are said to be stored as hashes only: a 32-bit hash (algorithm unknown)
  and a 64-bit hash. The 64-bit one is MurmurHash3 x64-128, seed 0, first half, over the
  lower-cased path without its extension (R).
- A resource payload is 16 zero bytes, then zlib streams, each zero-padded to a 16-byte
  boundary. Chunks inflate to 64 KiB (R P O).
- Only zlib has been seen. No Oodle (R P O).

### What our scanner assumes

`CarvingScanner` relies on three of the claims above, all adjustable through `CarveOptions`:
streams start on 16-byte boundaries; a stream that decodes to exactly 64 KiB and is
followed by zero padding continues into the next stream; anything else ends the entry.
These held on the real files (see above). It scans the whole file and does not trust the offset at
0x04. An entry is labelled a resource when its decoded data starts with eight zero bytes
and a pointer in `0x50000000..0x58000000` (P).

### Fingerprints for comparing versions

`Compare/ContentFingerprint` relies on the zlib framing (RFC 1950): each stream ends with the
Adler-32 of its decoded bytes, big-endian, in its last four bytes. The scanner already checks
that checksum for every stream it accepts, so an entry's streams' last four bytes, with their
decoded sizes, fingerprint its whole content without inflating it, and the same content
compressed differently gives the same fingerprint. Stored stretches (audio and video, which have
no checksum) are hashed with XXH64: their length and first and last 4 KB, or all of it when deep.
In a `.ttpf` pool, a texture's bytes in stored chunks are hashed directly; a compressed chunk
(zlib or BCPack) is hashed as a whole, so a change anywhere in a chunk marks every texture that
lies in it.

- Checked on the full install (2026-12-01): a snapshot of every archive and pool, compared with
  the folder read again, matched all 1,606,636 entries of 79 files. Reading only the trailers is
  quick: 245 s for the whole install one file at a time, 101 s three files at a time.
- Not checked: a real update. Only one version of the game exists here, so a change has only been
  seen on synthetic archives.

### Telling archives apart without their paths (2026-12-01)

The scan cache knows an archive by its size, modification time and a fingerprint of three 4 KiB
blocks (offset 0, the middle rounded down to 4 KiB, and the last 4 KiB). On the full install the
22 archives all differ in size already, and the first block (the start of the encrypted index)
differs between archives of the same size in any case; the fingerprint is there for a file that
was replaced in place with the same size and time. Reading the three blocks of all 22 archives
did not change the time the game takes to open from the cache (3.4–3.8 s, against `main`'s
3.4–5.9 s, back to back). On a copy of the real cache (44 path-keyed entries of format 4, plus 7
of format 3): the 22 archives in their current folder were taken over and rewritten, with
no rescan. The other 22 format-4 entries were the same archives scanned at
their earlier folder before the move (same scanner and namer versions, same size and
time). The first build left them; the takeover now deletes such copies of an archive it has taken
over. Format 3 entries were already stale and are trimmed as before.

## Resources

- Stored as 16 bytes (zero unless the member is encrypted, R; ignored, P) followed by
  independent zlib blocks: first the system part's, then the graphics part's. Each block
  starts within 15 bytes of the previous one's end (R). Some resources end in a short
  *uncompressed* block (16 or 48 bytes) that carving cannot find (R).
- Decoded system data starts with the root: a zero u64, then at `+0x08` a pointer to the
  page map (R P O). Page map byte `+8` is the number of system blocks, `+9` the number of
  graphics blocks (R P), each 1..32 (R; P allows 0..64 graphics). Its other bytes are zero (R).
- Pointers map flat: system offset = pointer − `0x50000000`, graphics offset = pointer −
  `0x60000000`, into the concatenated decoded parts (R P O). No page-size formula is known.
- `ResourceAssembler` follows exactly this. If a block is missing (a gap of more than
  15 bytes), the part stops there and the gap is reported.
- The scanner folds the streams that follow a resource within 15 bytes into the resource's
  entry, so the list shows one entry per resource. Its content is classified from the first
  block (drawable, fragment, drawable dictionary, texture dictionary, 0DRP metadata, text
  table). When that block does not settle it, the whole system part is read once while scanning.

## Textures

Dictionary at system offset 0 (R P O): `+0x20` pointer to u32 name hashes, `+0x28` u16
count, `+0x2A` u16 count, `+0x30` pointer to u64 texture pointers, `+0x38` u16 count,
`+0x3A` u16 capacity.

Texture record, 0x70 bytes (R O; P reads the starred fields only):

| Offset | Type | Meaning |
|---|---|---|
| +0x08 | u32 | Allocation in elements (× element size = bytes) |
| +0x0C | u16 | Element size in bytes |
| +0x18 | u64 | Pointer to pixel data (graphics part) * |
| +0x28 | u64 | Pointer to its own +0x50 |
| +0x30 | u64 | Name descriptor * |
| +0x38 / +0x3A | u16 | Width / height * |
| +0x3C | u16 | Depth: array slices, cube faces or volume slices |
| +0x3E | u8 | Dimension: 1 = 2D or array, 2 = cube, 3 = volume |
| +0x3F | u8 | DXGI format * |
| +0x40 | u8 | Tile mode, always 5 (R O; P: 0 = linear) * |
| +0x42 | u8 | Mip count * |

- Name descriptor: eight zero bytes then the name (R P O); or a keyed form whose first word
  is `0x50000000 + its own offset − 11`, followed by a u64 asset key (R O).
- Name hash = joaat(name); asset key = MurmurHash3 x64-128 low half (R, checked by the
  rpf9-explorer author against four textures).
- In dictionaries, arrays and cubes are stored slice after slice, each with all its mips (R O;
  checked for arrays). The only dictionary cube in the game is `lod_gobo_cube` in textures.rpf,
  an array of 26 cubes of 32×32 light gobos. Its faces are mostly dark, so the edge check cannot
  tell face orders apart there (3.1 against 3.2). By eye the order fits: cube 0's light on −Z
  falls off into the edges of −X, +Y and −Y that border −Z. Pools store them differently: arrays level by level, and cubes as a chain
  of smaller copies with the full cube last (see The full install).

Tiling (R O): 4 KiB or 64 KiB tiles whose element addresses interleave x and y bits; tile size
in elements depends on the element size (64×64 down to 16×16 for 4 KiB). Mips are stored
smallest first after one shared "tail" tile for the smallest levels, so mip 0 is last. Records'
tile mode 5 is AMD's SW_4KB_S. These AMD patterns are checked on the game for every element
size. PercyStar's other bit orders (x and y swapped for 1 byte; bits 6 and 7 swapped for
4 bytes in 4 KiB tiles) give mips that do not match, so the switch between them was removed.

Texture pool, `.ttpf` (R P O): `RDS5`, u32 entry count N, u64 virtual size (low 40 bits),
then N−1 u64 entries from offset 24: bits 0–25 file offset / 256, 26–29 codec (0 stored,
1–7 BCPack BC1–BC7, 8 zlib), 30–51 virtual offset / 4096, 52–63 padding. Chunk *i* runs
from entry *i* to entry *i+1*; the last entry is a sentinel (file size, virtual size).
`ETPF` follows at the next 256-byte boundary: version 634, count, area size, then 16-byte
records and a u64 asset key per texture. Record: u0 = width−1 (14 bits), height−1
(14 bits), tail mips (4 bits); u1 = streamed mips (3 bits), DXGI format (7 bits), depth−1
(11 bits), dimension (2 bits), mode (9 bits); u2 bits 0–20 = base page (×4096), 0 or
0x1FFFFF meaning "in another pool file". Mode bits 1–4 all zero means 64 KiB tiles (O R).
A texture's allocation runs to the next texture's start (R P O). Checked on the game: "tail
mips" is the number of levels in AMD's mip tail, and the mip count is tail + streamed. For
cubes the mode is 18 + 2 × streamed; flat textures have 0, 1, 2, 4, 5, 6 or a few 32–38, not
tied to size or tile mode in any way found.

**BCPack** is the Xbox Series decompression unit's rANS codec for BC1–BC7 data. Angel9 ports
bcpack-rs (MIT or Apache-2.0); its `docs/BCPACK_SPEC.md` gives the full description and how
sure each part is. In short:

- **The stream.** A chunk is one byte stream shared by 12 lanes (BC1, BC3, BC4, BC5) or 16 lanes (BC6H, BC7). Each lane is Microsoft's published rANS decoder (silicon-rans, MIT): fragments carry a 2–3 byte header, use 16 static models, and narrow the alphabet.
- **Sharing.** Lanes are fed from the stream in lane order, at most 8 bytes per clock, and hand over their symbols in lockstep. Each lane gives one symbol per 8 unpacked bytes. These rules were established by bcpack-rs on retail data.
- **References.** Every block record starts with two references, each a distance back in stream order: the index reference (lane 1) and the endpoint reference (lane 1 plus the zigzag of lane 0). Zero means the zero state. A distance past the chunk start reads a 255-entry dictionary of constants per mode.
- **Residuals.** The other lanes carry residuals against the referenced block: endpoint fields, and index positions through constant rank tables.
- **Block order.** Blocks come out in the texture's stored (tiled) order, so the result drops in where a zlib chunk's bytes would go.

What bcpack-rs reports:

- **BC3, BC4, BC5, BC7:** byte-identical to a reference decoder on every retail chunk (5,612 chunks).
- **BC1:** its rule converges on every sampled chunk, and its two fitted tables score close to plain BC1 on mip checks.
- **BC6H:** only the entropy layer is known.

**BC6H block rebuild** (Angel9's own code, written from a description of what SixNG and
rage-texture, both GPL, and bcpack-gpu-sdk, MIT/Apache, implement alike; facts only, no code
or tables taken):

- **Lanes.** Each lane gives two symbols (E, O) per block; `il(E, O)` puts E on the even bits and O on the odd ones.
  - Lanes 0 and 1 are the references.
  - Lanes 2–4 are the w residuals of R, G, B: `il` into 16 bits, then zigzag.
  - Lanes 5–7 are the x residuals: `il` into 10 bits.
  - Lanes 8–10 are the y (E) and z (O) residuals, one symbol each.
  - Lanes 11–14 are index rows 0–3: E covers columns 0–1 and O columns 2–3, and each symbol holds two 4-bit zigzag deltas. The left pixel takes the odd bits, except in row 3, where it takes the even bits.
  - Lane 15 is the BC6H mode 0–13 (E) and the partition (O), neither predicted.
- **States.** States are MSB-aligned: 12 endpoint fields in 16 bits each, 16 indices in 4 bits each. A field of width b reads the top b bits of its predictor, adds the residual modulo 2^b, and is stored back as `value << (16 − b)`. The zero state is half range (0x8000, and 8 for indices). So a block can predict from a block of any mode.
- **Transformed modes.** The deltas stay raw bits, with no sign extension in this layer. w's bits above 10 count in block order: Direct3D reads them reversed in modes 12 and 13.
- **One-region blocks.** A one-region block hands on z = x, and y = w (mode 10), or in transformed modes w's low delta-width bits with the top bit flipped.
- **Anchor indices.** They lose their top bit when packed; valid streams keep it at 0.
- **References past the chunk start.** These read two preset tables (endpoint and index), slots 1–255, one table for all modes. No exact values are public: SixNG's are fitted to mip comparisons, and GPL. Angel9 has none, so a block that depends on one is unknown, and a chunk is shown only if none of its blocks is.

The port reproduces bcpack-rs's synthetic test vectors and golden hashes byte for byte. On the real pools here, mip 0 decoded from BCPack and halved matches the stored mip 1:

- medians of 36 dB (BC1), 32 dB (BC1 sRGB), 36 dB (BC3), 40 dB (BC5), 38 dB (BC7) and 45 dB (BC7 sRGB);
- against 16–26 dB for a flat mean colour.

That checks the BC1 tables and the other modes' rebuild on retail data.

## Metadata

PSIN files and 0DRP resources hold the same model: a schema (structs, fields, enums) and
numbered data blocks. Pointers inside blocks are `(offset << 20) | block number`, block
numbers from 1 (R P; PercyStar's other reader masks only 12 bits). Resources may also hold
plain system pointers.

- `PSIN` (R P): sections of a 4-byte tag and a **big-endian** length that includes the
  8-byte header; contents little-endian. Either PSIN LSCH LENM LSNS LGID LRSC CHKS (decoded)
  or PSIN PMAP PSCH PSIG STDN STNS CHKS (sections listed only; nobody decodes it).
  - PSIN: rows of u32 type, u32 size, 8 bytes `0xAA`; ended by eight `0x70` bytes; then the
    blocks, each on a 16-byte boundary. A block's type is a struct hash, or a field kind for
    plain values (0x10 = string heap).
  - LSCH: 32-byte struct headers (hash; eight `0xAA` at +16; u32 size at +24; u16 field
    count at +30), then every struct's 16-byte fields (name hash, offset, kind, subcode,
    u16 element index, u32 reference). Name hash 0x100 marks an element descriptor.
  - LENM: 24-byte headers (hash; eight `0xEE` at +8; u32 count at +16), then 16-byte values
    (i64 value, u32 name hash). LRSC: "0DRP", version, root block number at +24.
  - CHKS (R only): 20 bytes, big-endian file length, checksum and an unknown platform word.
    Checksum = joaat from seed `0x3FAC7125` over every byte **sign-extended**, with the
    length and checksum words counted as zero.
- `0DRP` version 122 (= "0DRPz", the `z` being 122) at resource `+0x10` (R P): root block at
  +0x20, struct table pointer +0x28 (32-byte rows: hash, field pointer +0x10, size +0x18,
  field count +0x1E), block table pointer +0x38 (16-byte rows: type, size, pointer),
  counts at +0x48 (structs), +0x4A (enums), +0x4C (blocks). The enum table is not located.
- Field kinds (P, cross-checked with R where both read them): 0x01 bool, 0x05 struct,
  0x07 pointer, 0x10–0x17 s8 u8 s16 u16 s32 u32 s64 u64, 0x20 half, 0x21 float, 0x30/0x32
  vec2/vec3, 0x31/0x33/0x34 vec2/vec3/vec4 in 16 bytes, 0x35/0x36 matrices, 0x42 string
  pointer, 0x44 string pointer + u16 length, 0x4A/0x4B/0x4D hash, 0x4F hash64, 0x50 inline
  array (count = reference), 0x52 array (pointer, u16 count at +8), 0x5C array (u32 count,
  pointer at +8), 0x60–0x62 enums, 0x63–0x65 flags, 0x71/0x75 maps (not decoded).
  R reads 0x14 as a float in one place; P as s32.
- Text tables (P): a 0DRP resource whose first block has type `0xA8478889`: 16-byte rows,
  u64 at +8 pointing into a string block (type 0x10). On the full install (2026-11-27) all
  9,168 tables the scan types as text tables read this way, none failing: 129,976 non-empty
  strings (strings repeat across tables, such as clothing names). The 2,603 texture
  dictionaries all read too (6,738 textures).
- `RBF0` (P): binary XML. FF FF closes an element, FD FF + u32 length is text, FB FF skips
  four bytes; otherwise a name index (new names: u16 length + bytes) and a type: 0x00
  element (+6 unknown bytes), 0x10 u32, 0x20 bool, 0x30 u8, 0x40 float, 0x50 3 floats,
  0x60 string.

## Models

Drawables (`.#dr`), fragments (`.#ft`) and drawable dictionaries (`.#dd`). Layouts from R and
P, which agree wherever both read a field; R checks more and was the tiebreaker. Nothing
from O. All values are system-part offsets unless they are said to be graphics pointers.

**Telling them apart** (R; P relies on name strings instead):

- A **drawable dictionary** has a texture dictionary's root (`+0x20` hashes, `+0x28` u16 count,
  `+0x30` item pointers, `+0x38` u16 count) whose first item is a drawable. A texture record
  never passes the drawable test, because its `+0x08` is non-zero.
- A **fragment**'s `+0x18` points to a drawable. In a lone drawable, `+0x18` is the skeleton,
  which fails the drawable test: its pointers read as floats around 8.6e9.
- Otherwise the root is a **drawable** if it passes the test.

| What | Offset | Meaning | Sources |
|---|---|---|---|
| Drawable | `+0x08` | page map; 0 inside a dictionary or fragment | R |
| | `+0x10` | shader group (a fragment's may be 0) | R P |
| | `+0x18` | skeleton: `+0x28` bones (0x50 bytes each), `+0x6C` u16 count | R P |
| | `+0x2C` | radius; `+0x30`/`+0x40` bounds min/max (3 floats each) | R (bounds also P) |
| | `+0x50`…`+0x68` | LOD groups 0–3, 0 = most detailed; LOD 0 required | R P |
| | `+0xA8` | name, e.g. `bk_04_slod.#dr` | R P |
| LOD group | `+0x00`, `+0x08` | model pointers, u16 count (1–256) | R P |
| Model | `+0x08`, `+0x10` | geometry pointers, u16 count | R P |
| | `+0x20` | u16 shader index per geometry (P: by position when missing) | R P |
| | `+0x34` | render mask; bit 0 = main pass | P |
| Geometry | `+0x08` | vertex buffer: `+0x08` u32 count × `+0x0C` u16 unit = bytes, `+0x18` graphics pointer, `+0x40` declaration | R; P reads the same fields at `+0x50` inside the geometry, with `0x1601` at `+0x60` |
| | `+0x40` | index link → index buffer, same count, unit and pointer fields | R P |
| Declaration | `+0x138` | u32: bit 0 set, vertex count = value >> 10 | R |
| Fragment | `+0x18` | first drawable; more follow every `0x110` bytes | R P |
| | `+0x30` | u16 slot count; with 2 slots the first may be empty | R |
| Dictionary | `+0x20`, `+0x30` | u32 name hashes, drawable pointers | R P |

**Vertex buffer** (graphics part, R P). Bytes 0–63 are 16 u32 words, one per attribute:
0 position, 1 colour, 3 first texture coordinates. In each word, bits 0–3 are the type, bits 5–8
the element size / 4 and bits 9–31 the stream offset / 4. P reads `>> 7` as the offset,
which is the same for 4-aligned offsets. Each attribute is its own array.

| Low 7 bits | Means |
|---|---|
| `0x63` | position, 3 floats |
| `0x42` | position packed in 8 bytes; or, as texture coordinates, 2 floats |
| `0x28` | texture coordinates, two SNORM16 |
| `0x26` | colour, RGBA8 (R) |

Packed positions (R P):

- Read the 8 bytes as a u64 q. Then X = bits 8–31, Y = bits 0–7 plus bits 32–47 shifted up by 8, and Z = bits 48–63.
- Each value is bias (`+96`) + scale (`+112`) × field.
- The u32 axis value at `+108` then reorders them: 0 gives (Z, Y, X), 1 gives (Y, Z, X) and 2 keeps (X, Y, Z).

SNORM texture coordinates:

- R: value / 32767 × the float at `+124`.
- P: value / 8192.
- These agree when that float is 4. Angel9 uses R's reading when the float is sensible, otherwise P's.

The vertex count comes from the declaration (R). Without one, the positions run until the next stream starts (P).

Normals, blend weights and blend indices: see Skeletons, skins and normals below (worked out and
checked on the full install; neither R nor P decodes them).

**Meshlets** (graphics part, R P):

- **Header.** u32 flags:
  - bit 31: references are 16-bit (otherwise 32-bit, R);
  - bit 30: a bone palette follows, and only the low 16 bits count clusters.

  Then u32 triangles and u32 references.
- **Clusters.** 16 bytes each from `+12`. In u32 P, bits 0–6 hold vertices − 1 and bits 7–13 triangles − 1. Bits 14 and 15 are bit 16 of the vertex and triangle starts. u32 Q holds the low 16 bits of both starts.
- **Triangles.** A u32 each, with three 7-bit corners local to the cluster. A corner maps to the vertex `reference[clusterVertexStart + corner]`.
- **References.** These follow the triangles.

P reads only the starts and takes a cluster's triangles to run until the next cluster starts. R checks the counts in P. Angel9 uses the starts and notes any disagreement.

**Materials** (R P):

- **Shader group.** `+0x08` holds an embedded texture dictionary, `+0x10` the shaders and `+0x18` a u16 count.
- **Shader.** `+0x00` is the name hash and `+0x04` holds the constant `0x6D657461`. `+0x10` points to texture slots, and `+0x20` to a parameter table: `+1` u8 texture count, `+4` u8 parameter count (R), then 8-byte entries of u32 hash and u32 value from `+8`.
- **Render bucket.** The low four bits of the shader's byte at `+0x39`: 0 opaque, 1 alpha
  (glass, leaflets), 2 decal, 3 cut-out, 6 water (V; the high bit 0x80 is another flag).
  Checked here on 26 models (trees, bushes, ivy, fences, buildings, leaflets, 2026-11-27): every
  leaf, ivy and chain-link material is 3, and its colour map's alpha is below 128 on 35–90% of
  texels; dirt, sign and road-marking materials are 2; building walls 0 with alpha 255
  everywhere; leaflets 1. Only cut-out shaders use alpha as coverage (V: cutting by alpha on an
  opaque shader opened a roof).
- **Colour maps are stored sRGB**: BC1/BC3/BC7 `_UNORM_SRGB` (DXGI 72, 78, 99) on every colour
  map seen in that sample; normal maps are BC5 (linear).
- **Texture parameters.** A value whose low two bits are clear names slot value / 4.
- **Slots.** A slot is a texture reference when its u32 at `+0x10` is `0x980`. Its `+0x30` points to a descriptor: the 64-bit asset key at `+8`, the 32-bit name hash 8 bytes before the descriptor (R), or 8 zero bytes and a name.

The colour map is the first of `diffusetex`, `diffusetexture`, two layer slots, `diffusetexture_layer0`–`7`, `diffusetex2/3` and `diffusetexture2/3` that is present (joaat of the lower-case names, R; checked here).

The normal map is the first of `bumptex`, `bumptexture`, `normaltexture` and `normaltex` (R; joaat checked here). Normal maps:

- are mostly BC5, with Z rebuilt as √(1 − x² − y²) (R P);
- are treated as DirectX style, green following v downwards. R flips green for OBJ export, which implies this; nobody has checked it. Angel9 flips green for OBJ and GLB.

**Finding textures kept elsewhere.** Asset keys tie a material to a texture wherever it lives (R P): in another texture dictionary, or in a `.ttpf` pool's key list.

- R looks in its loaded texture sources, then in sibling game texture folders.
- P indexes every `.ttpf` under the dump root.
- Angel9 matches by asset key, then name hash, then name. It looks in:
  1. the resource itself;
  2. open archives' texture dictionaries (only resources the scan marked as texture dictionaries, or could not tell, are read);
  3. open pools;
  4. pools beside an open archive.

  Made-up names (`texture_…`) are never matched.

**What is not applied** (by R, P or Angel9): fragment physics and damage, and material maps other than colour and normal.

P hides geometry used only by models without render-mask bit 0 (shadows and proxies). Angel9 does the same and says so in the notes.

Winding: the stored normals agree with cross(b − a, c − a) for the triangles as stored (mean
dot 0.98 on weapons), so front faces wind counter-clockwise. Viewers still draw both sides.

### Skeletons, skins and normals (checked on the full install, 2026-11-27)

A drawable's `+0x18` points to its skeleton. Checked on every skeleton in data.rpf (2,895,
weapons) and packs.rpf (16,817, characters, animals, clothes): 19,712 skeletons and 623,076
bones, none failing.

| What | Offset | Meaning |
|---|---|---|
| Skeleton | `+0x20` | bone id map: 16-byte entries (u32 key, u32 0, …), keys are names' joaat and 16-bit tags; `+0x18` u32 buckets, `+0x1C` u32 entries |
| | `+0x28` | bones, 0x50 bytes each |
| | `+0x30` | inverse bind matrices: 4×4 floats per bone, rows, translation in the last row, the fourth column −0 |
| | `+0x38` | rest matrices relative to the parent (the fourth column holds other values; not read) |
| | `+0x40` | u16 parent per bone |
| | `+0x60`, `+0x64`, `+0x68` | three hashes (not the animations' `+0x2C`; not used) |
| | `+0x6C`, `+0x6E` | u16 bone count, twice |
| Bone | `+0x00` | rotation relative to the parent (x, y, z, w) |
| | `+0x10` | translation relative to the parent; `+0x1C` u32 joaat of the lower-case name (matched in every bone) |
| | `+0x20` | scale (1, 1, 1 in every bone) |
| | `+0x30` | name pointer ("SKEL_Spine3", "door_dside_f", "Wpn_LOC_Stock") |
| | `+0x40` u16 flags, `+0x44` u16 next sibling, `+0x46` u16 parent (0xFFFF: root), `+0x48` u16 index, `+0x4A` u16 tag, `+0x4E` u16 index after the last descendant | |

- Parents always come before their children.
- The rest pose composes as scale, rotate, then move, local × parent (row vectors). Its inverse
  matches the stored inverse bind matrices to 6·10⁻⁵ in every bone.
- 12,298 skeletons in packs.rpf have several roots (cloth bones of clothes).

**Vertex streams** (descriptor slots of the vertex buffer; counted over 41,233 geometries in packs.rpf and 3,314 in data.rpf):

| Slot | Low 7 bits / size | Meaning |
|---|---|---|
| 2 | `0x21` / 4 | normal, octahedral: x = bits 0–9, y = bits 10–19, each v / 511.5 − 1; bits 20–31 hold something else. Some meshes have `0x27` here instead (not read) |
| 6, 7 | `0x26` / 4 | blend weights, four bytes per slot; a vertex's weights sum to 255 (100% of weapon vertices, 95% of packs.rpf ones within ±2) |
| 8, 9 | `0x25` / 4, `0x0C` / 16 | blend indices: four bytes, or four u32 of which the low 16 bits count (vice-lens also names `0x4A`, four u16) |
| 1 | `0x26` / 4 | vertex colour |
| 11, 18, 19 | `0x27` / 4 | tangent-like, not read |
| 12, 13 | `0x26` / 4 | not read |
| 17 | `0x04` / 16, `0x4B` / 8 | not read |

- **Normals:** the octahedral reading was found by testing 40 encodings against face normals. It
  gives a mean dot of 0.91 on a weapon part and 0.89 on a dog's body, against 0.74 for the next
  best. Over whole archives the stored normals agree with the area-weighted face normals at a
  mean dot of 0.977 (data.rpf) and 0.922 (packs.rpf, fur and layered cloth).
- **Bone palette:** model `+0x14` u16 count, `+0x28` the bones' joaat hashes, ascending (27,481
  of 27,484 palettes in packs.rpf). Weapons point to none: their indices count the drawable's
  own bones, and `+0x14` is the bone count. Vehicles point to a bit set of the bones they use,
  with `+0x14` the skeleton's bone count, and also count the drawable's own bones. Angel9 takes
  a palette only when its entries ascend. No meshlet has bit 30 set.
- **Stored positions are the bind pose**, in model space: a vehicle's windscreen centres at
  (−0.11, 1.84, 0.90) and its bone at (0, 1.72, 0.97).
- **Where skeletons are:** weapons (data.rpf) and vehicles (levels.rpf: `ambulance`, `bmx`,
  `cruiser`… with `_hi` and `_mid`; 425 bones in the ambulance) carry their own. Animals and
  people are split up. A fragment holds only the skeleton (`crm_dog_poodlestandard_f_00`, 141
  bones; `ambient_malebody`, 560; `ambient_femalebody`, 596; about 950 B of graphics).
  Drawable dictionaries hold the parts (`…_body_00`, `…_head_00`, `tshirtcrewneck_mr1_…`;
  three per part).
  - Only 21% of the palette hashes of packs.rpf's clothes are in the clothes' own (cloth)
    skeletons. The rest name the body's bones.
  - The `_mr1_`, `_fr1_`, `_mb1_`… code in a part's name gives the body: m/f, then r regular,
    b heavily built (`…bb`), o heavy (`…xxl`), k or c child, i infant.

Angel9 finds a part's skeleton among the archive's fragments:
1. The fragment whose name starts the part's name, if it has every bone the part names.
2. Otherwise the fragments that cover about as many of the part's bones, ranked by how close
   each bone sits at rest to the middle of the vertices it moves. Ties go to the body named in
   the part's name. Tested on the full install:
   - a dog's body: its own fragment, 29 of 29 bones, in 1 ms;
   - a woman's jumpsuit: `ambient_femalebody`, 112 of 116, where the infant body had the same
     count;
   - a man's feet: `ambient_malebody`, 65 of 65;
   - a man's T-shirt: `ambient_malebody` merged with its own 51 cloth bones, 77 of 124.
3. Bones no skeleton has follow the bone nearest the middle of their vertices.

## Animations

Layouts from rage9-re (**A**, `docs/ANIM_FORMAT.md` and `src/anim.rs`) and vice-lens (**V**),
checked on the full install. Angel9 reads the clip dictionaries of any archive. anim.rpf holds
most; story000.rpf and levels.rpf hold others. The scan cannot tell them from other resources,
so the animation catalogue finds them after the scan (see the README).

**What anim.rpf holds** (61,524 resources the scan left unnamed):
- **52,923 clip dictionaries:** 294,836 clips playing 191,042 animations.
- **8,579 dictionaries of another kind:** the same root and map, but where a clip keeps its type
  at `+0x20`, these keep a pointer, and their name moves to `+0x38`. All lie in the last part of
  the file (`gameplay@vehicles…`, `gameplay@locomotion…`, `gameplay@ai_combat…`,
  `gameplay_behaviors@male`). They are probably motion-matching or blend data. Not decoded.
- **22 frame-filter dictionaries** (`pack:/upperbodynoarms_filter.iff`). They have a texture
  dictionary's root (`+0x20` hashes, `+0x30` items) with 0x40-byte items. Not decoded.

story000.rpf holds 9,189 clip dictionaries with 145,865 clips (rigs `player`, `wagonprison01x`,
`tr3`…); 3 more could not be read. levels.rpf holds 6.

The rig named in an animation's name is also the name of the rig's skeleton fragment and the
prefix of its parts (`crb_flamingo_american_m_00` → fragment `crb_flamingo_american_m_00` and
drawables `crb_flamingo_american_m_00_body_00`, `_feather_00` in packs.rpf; checked 2026-11-27 for
the flamingo, which global search uses to play a clip on a model of its rig). The catalogue's
rig comes from one animation; some dictionaries (`…@flamingo@land@flamingo_fight`) get none
there although their animations name one, so search reads the dictionary for it.

| What | Offset | Meaning | Sources |
|---|---|---|---|
| Dictionary | `+0x38` | name pointer ("gameplay@creatures@air@bird@flamingo@land@idle@variation@idle_f"), `+0x40` u16 length | A |
| | `+0x48`, `+0x50` | clip map buckets, u32 bucket count (V reads the count at `+0x40`, wrongly here) | A |
| | `+0x70`, `+0x78` | animation dictionaries, u16 count | A |
| Map node | `+0x00`, `+0x04` | u32 clip hash, u32 dictionary hash; `+0x08` clip, `+0x10` next node | A V |
| Clip | `+0x20` | u32 2 (type; V reads only this type) | V |
| | `+0x28` | name ("pack:/idle.clip") | A V |
| | `+0x58`, `+0x5C` | clip hash, dictionary hash | A |
| | `+0x68` | → { parts pointer, `+8` u16 count, `+0x10` f32 duration } | A V |
| | `+0x78` | f32 duration | A V |
| Clip part | 0x38 bytes | animation pointer, `+8` its hash, `+0x28` start, `+0x2C` end, `+0x30` rate | A V |
| Animation | `+0x24`, `+0x26` | u16 frames, u16 frames per block | A V |
| | `+0x28`, `+0x2C` | f32 duration, a hash (not the skeleton's) | A |
| | `+0x30` | name ("pack:/bird_large_land_q5@crb_flamingo_american_m_00@0@30_0.anim"; the second word names the rig) | A V |
| | `+0x50`, `+0x58` | block pointers, u16 count | A V |
| | `+0x60`, `+0x68` | tracks (12 bytes: u32 bone, u32 type, u32 format), u16 count | A V |

- **Several animations per clip:** 254,742 of the 294,836 clips play more than one. Each part
  has its own range and rate; Angel9 applies them in order.
- **Track bone:** joaat of the bone's lower-case name, matched against the skeleton's names.
  Bone 0 is the mover (root motion): `moverabsoluterotation` (`0x103CA38A`, quaternion),
  `moverabsolutetranslation` (`0x7E58C0A0`, vector) and others (see Characters and vehicles,
  The mover).
- **Track types:** joaat of `bonerotation` (`0x98E1750C`), `bonetranslation` (`0xF791A95F`),
  `bonescale` (`0x7AAA9F60`, matched here), `genericcontrol`, `facialtranslation` (`0x364D3BDB`,
  matched here; format 3 in facial clips), camera tracks and others.
- **Formats:** 0 quaternion, 2 vector, 4 float; 3 occurs and is kept as read.
- **Matching clips to skeletons:** the animations' `+0x2C` hash differs from all three skeleton
  hashes, so clips are matched by the bone hashes they move. Across anim.rpf there are 1,240
  distinct sets of bones.

**Blocks** (A; all checked):
- **Header:** `+0x0C` the size of the channel descriptors (from `+0x20`), `+0x10` where the slot
  tables end, `+0x16` u16 frames, `+0x18` u16 bytes per frame, `+0x1C` u16 bits per frame of
  class 4, `+0x1E` u8 11.
- **Layout:** the descriptors (classes 0, 1, 2, 4, 5 and 10, in that order), then the per-frame
  bits, then 11 u16 channel counts, then each class's u16 slots, padded to four. The slot tables
  end exactly at `+0x10` in every block.
- **Frames:** every block after the first repeats the previous block's last frame. The blocks'
  frames minus one per extra block give the animation's frames in all 191,042 animations.
- **Slots:** track *t* owns slots 4*t* to 4*t* + 3.
- **Channel classes:**
  - 0: constant quaternion, w rebuilt;
  - 1: constant vector;
  - 2: constant float;
  - 4: per frame, bits × step + offset. The bits add up to the header's bits per frame in every block;
  - 5: a per-frame index into a table;
  - 7: rebuild one quaternion component from the other three;
  - 8: normalize the quaternion;
  - 10: curves of second differences in superblocks of 64 frames. Each superblock starts at its
    anchor with zero velocity. The step past a full superblock must land on the next anchor, and
    the stored lane offsets must match the unary widths; both checks pass in every curve.
- **Unknown:** classes 3, 6 and 9 appear in the 25 animations that do not decode.
- **Bits:** read lowest first.
- **Quaternions:** every one of the 2,606,549,728 quaternion samples decoded has length 1 within
  3.6·10⁻⁷.

**Storage quirk:** about one clip dictionary in seven stores its second (last) system block
uncompressed, filling the gap up to the next zlib stream, as some metadata resources do (see Map
placements). Read that way, they decode.

## Characters and vehicles

Worked out on the full install (2026-11-27); no other tool's description was used for the
wardrobe layout. Field and struct names are hashes the schema stores; meanings come from what the
values do.

**Wardrobes.** packs.rpf has 2,715 0DRP metadata resources whose root struct is `0x8DCB4CF5`, one
per character: 2,453 people and 262 animals. By the body their parts are made for (a heavy or a
child's build that any part names counts first, since regular-build accessories are shared):
1,348 "mr1", 879 "fr1", 132 "mb1", 35 "fb1", 33 "mo1", 13 "fo1", 5 "mk1", 4 "mc1", 1 "fc1", 3 "mi1".
2,106 are named from their own parts; 609 ambient people have only shared parts.
Read through each resource's own schema they hold 612,950 items and 89,202 outfits (1.0–1.3 s for
all, on 6 of 24 threads). The archive's index (encrypted) is what would name them; Angel9 names them
from their own parts.

| Struct | Field | Type | Meaning |
|---|---|---|---|
| root `0x8DCB4CF5` (192 B) | `0x05269A03` | inline array of 2 | item lists: people use the first, animals the second |
| | `0x9BCF5F90` | inline array of 2 | outfit lists |
| list (48 B) | `0x593BC9C3` | array | its records (items or outfits) |
| item `0xF795E8BA` (88 B) | `0x65121749` | hash | id; for an item that is a drawable as it comes, the joaat of its name |
| | `0x080EEC39` | hash | the item it is built on, 0 for none (may be in another wardrobe) |
| | `0xEBACF18C` | array | layers |
| | `0xB53667BE` | hash | category: "shoes", "pants", "HAIR", "eyes", "teeth", "tshirts", "boots", "shirts", "shorts", "tanktops", "gloves", "fullbody" matched; others not known |
| | `0xC4D75D79`, `0xF4FB3DEC`, `0xAB5D2A85` | u8 | red, green, blue tint (white and black: none) |
| layer `0x37E52277` (184 B) | `0x3EADDCD7` | hash | variant: "BASE", "LEFT", "RIGHT" or one an item defines (a shirt tucked, sleeves rolled) |
| | `0xE7CB9E1B` | struct `0x147FDAB5` | what is drawn: |
| | → `0x41ACF8EB` | hash64 | the drawable dictionary's name as an asset key (Murmur3 of "feet_fr1_000_nude_cull") |
| | → `0xEAD733FC` | hash64 | colour map key: 3,948 of 4,349 distinct keys are pool textures (peds pools), mostly sRGB BC1/BC7 |
| | → `0xD689B17F` | hash64 | normal map key: 3,522 of 4,158 are pool textures, mostly BC5 |
| | → `0x9D1000D8` | hash64 | shared by layers of one drawable; 4 of 3,156 are pool textures (meaning not known) |
| outfit `0xA9D57751` (80 B) | `0x65121749` | hash | id |
| | `0xFB5BB20D` | array of `0x67E54CB2` | parts: id (an item, or another outfit to include) and variant |

- **Items are built on one another:** a look names an item (a colourway), which names the item it
  is built on (a skin tone, a variant set), down to the one that names the drawable. Each sets what
  it sets; the rest comes from below. All 810,895 outfit parts resolve to an item or an outfit;
  89% within their own wardrobe, the rest in another.
- **What Angel9 keeps:** all wardrobes as objects are 179 MB, and reading them in parallel left the
  app 0.8–0.96 GB more private memory 20–40 s after opening the game. Angel9 keeps per archive only
  each wardrobe's entry offset, name and body; the items and the outfits as sorted
  `(id << 32) | wardrobe` arrays (a wardrobe's own definition comes first; where only others
  define an id, the first of them in the archive is used); and every drawable key a layer names as a sorted array with its wardrobe (the
  "Worn by" index): 52,681 item ids, 36,073 outfit ids and 170,144 part–wardrobe pairs, 2.4 MB on
  disk for packs.rpf (`wardrobe-cache`). A wardrobe is read again, in a few milliseconds, when its
  character is shown, along with any it builds on. Measured on the full game (private bytes 20 and
  40 s after opening it, caches warm): 1,498–1,577 MB, against 1,542–1,556 MB with characters
  turned off and 1,961–2,185 MB (2,365–2,503 MB the day before) when every wardrobe was held.
- **Looks:** outfits no other outfit of the wardrobe includes: 45,974, with 1,041,427 parts; 579,063
  name a drawable, and 576,861 of those (99.6%) are models in packs.rpf. 44,521 looks (96.8%)
  have every part.
- **Part versions:** each part is three drawable dictionaries in a row: the first has two levels of
  detail, the second the most vertices, the third the fewest (head: 2,958, 8,983 and 599 vertices).
- **Skin parts** (heads, hands, feet, an animal's body) name colour and normal maps that replace the
  drawable's own `diffusetex` and `bumptex`. **Clothes** name a black 512×512 BC1 placeholder
  ("DONTDEDUPE") as their colour map; their own shaders have no `diffusetex` but a packed material
  map (`0xC6F46E79`, BC7), another BC7 (`0x739E3D0D`) and a BC4 (`0x8ADB8480`): layered materials,
  not decoded.
- **Bodies:** a person's "hand" part is the upper body with arms (z −0.05…0.56 for mr1), "feet" the
  pelvis and legs (−1.00…0.05), "head" the head and neck (0.51…0.82). The skeleton is
  `ambient_malebody` (560 bones) and so on, as the body code says.
- **Hair, beards, brows, lashes, body hair and fur** are one dictionary each with one triangle of 3
  vertices at the head (a placeholder): the strands are grooms, below.
- **Part rigs:** some parts carry their own small skeleton whose roots sit near the origin while the
  part is at its place on the body (the eyes' 43-bone rig, a bracelet's bone). Skinning at rest is
  unchanged by that; clips that move those bones put them where the game's hierarchy has them, so
  Angel9 hangs such roots under the nearest "SKEL_" bone and lets clips move only the body's bones.
- **Helper bones:** the body skeleton has 51 prop holders (`PH_`), 40 orientation helpers (`OH_`),
  IK targets (`IK_`), `Camera` and `Capsule`, which carry no skin. Clips move them as the game's
  systems need: a walk throws `PH_L_Hand` 5 m up. Angel9 keeps them at rest on a character put
  together from parts.
- **Unweighted vertices:** the eye caps (`eyecapsgeneric_mr1_000_…`) are skinned to one bone
  (`BM_Head`) and store weight 0 on 526 of 544 and 334 of 352 vertices. Such a vertex follows its
  first joint (as GLB has it), or it stays behind when the body moves.

**Grooms** (strand hair and fur). Facts from SixNG and Percy6Stars (facts only, see
THIRD-PARTY-NOTICES.md), checked on the full game (2026-12-01): packs.rpf holds 20,010 of them
between `0xF1264010` and `0x113A3B010`, all of which read. They share a root layout with other
simulated parts: the byte at +0x1A is the family (3 groom; 2 cloth, 1 and 5 other parts: 343, 1,233
and 5,560 with the family key, and many more small family-5 resources without it), the u32 at +0x1C
is `0x7D8F3DB3`.

| Where | Field | Meaning |
|---|---|---|
| system +0x08 | pointer | the page map |
| +0x30, +0x40 | 2 × vec4 | the piece's box at rest (shared by its levels of detail) |
| +0x50, +0x60 | 2 × vec4 | this file's own box (differs a little between levels) |
| +0x70 | pointer | a buffer descriptor: +0x08 u32 size in dwords, +0x10 0x1380, +0x18 graphics pointer |
| +0x98, +0xA0 | u32, pointer | bones the guides follow, as joaat of their names: body bones (`BM_Head`, `BM_Occipitalis`, `EarRig_L_Canal`…) |
| +0xC8, +0xCC | hash | presets (context, level of detail); one is `default_short` |
| +0xDC, +0xDE | u16 | root triangles, guide strands (equal to the graphics header's in all 20,010) |
| +0xF0 | f16 | one strand's width: 0.2–0.3 mm |
| graphics +0x00…+0x1C, +0x30…+0x4C | 8 + 8 × u32 | section offsets A0–A7 and B0–B7 |
| +0x58, +0x5A, +0x5C | u16, u16, u32 | guides S, root triangles T, points per guide K (2–80) |
| B5 | S × K × 4 f16 | the points, guide by guide from the root, metres, Z up; 92% inside the box |
| B4 | T × 3 u16 | root triangles over guide indices |
| B6 | T × 4 bytes | first byte: how many strands the game grows in the triangle (248 million in all) |
| A4, A5 | S × 8 u8 each | per guide, bone indices into the list and weights; every guide's sum to 255. Unweighted slots may name no bone |
| A2 | S × 2 f16 | root texture coordinates (reported) |
| B0, B1–B3 | | per-strand lengths, simulation data (reported, sizes checked) |

- **Levels of detail** are separate files with the same piece box and points per guide and
  fewer guides (a long hairdo's top: 368, 224, 143, 80 guides).
- **Which grooms a part has:** a piece table follows the grooms (0x113B56010, 288,976 bytes):
  256 groups of 528 bytes (16 control bytes, then 16 slots of 32: u64 key, 16 zero bytes, a
  pointer). The key is the placeholder's asset key: 2,664 of 2,896 match part names Angel9 knows.
  The pointer leads to a u32 byte length and, from +4, u64 piece ids (1–13 per part; 7,791 in all).
  A piece id is the asset key of the groom file's name, which is the placeholder's with `_full`
  replaced by the piece: `hairpixie_fr1_000_straight_l04_non_sr_n_base`, `…_top`, `…_bottom`,
  `…_top2`; fur adds the piece to the whole name (`…_fur_head_con_mec_work_00_head`). Hashing
  the part names with Angel9's 390,000 names names 59% of the pieces; 285 ids are listed by
  several parts (shared pieces). Groom files store no id of their own, and the archive's index,
  which names files, is encrypted, so Angel9 cannot tie a groom to its part. Large files lie in
  the archive in the order of their names (36 small grooms are packed into gaps), but matching
  grooms to parts by that order goes wrong: the table also lists cloth and other parts' pieces,
  and shared ones lie elsewhere.

**Faces** (facts from SixNG, not checked here unless said). Heads store no expression shapes.
- **Identity:** sets of four unnamed resources after the heads (131,312, 23,936, 13,712 and
  5,072 bytes, the system part naming the base head at +0x58, joaat of `head_mr1_base_000_m_full`)
  hold one u64 per vertex: 24-bit X and Y, 16-bit Z, scaled by a step and added to a base. Their
  sizes fit 240 + 32 + 8 × vertices for the heads' 2,958 and 1,680-vertex versions (checked).
- **Expressions:** face clips (`face@face_human@gen_female@faceposes`…) move no bones on people: 78
  float and 10 two-dimensional `facialtranslation` controls (track id = joaat of the control name).
  The game turns them into shapes through compute networks kept as other resources, which
  Angel9 does not read. Animals' face clips also turn a few bones (a bear: 11).

**The mover** (bone 0): track types are joaat of `moverabsolutetranslation` (`0x7E58C0A0`),
`moverabsoluterotation` (`0x103CA38A`), `moverrotationfrominitialorientation` (`0xBD8D191D`),
`moverdeltatranslation`, `moverdeltarotation` and `footcyclephase` (names from SixNG, hashes checked).
A walk carries six mover tracks, so they are taken by type. The way since the start, applied after
the pose, is M(t) · M(0)⁻¹ (row vectors): the mover's travel turned back by its first
orientation, so the character walks off the way it faces (a walk: 3.3 m in 2 s).

**A quaternion with no w:** some tracks store x and y, rebuild z (class 7) and have no channel
for w. Rebuilding from a w of 0 turned `SKEL_Spine4` half round in a walk and folded the body over
(its head below the pelvis); a component no channel stores is now the identity's (w 1).
- **Watches** are skinned to `Watch_Case`, whose parent `Watch_Root` the body keeps at (0, 0, −1),
  under `SKEL_ROOT`: the game moves it onto a wrist at run time; the watch's own skeleton has
  `Watch_L_Wrist` and `Watch_R_Wrist` (its BASE and RIGHT variants).

**Vehicles.** levels.rpf keeps each vehicle as fragments `ambulance` (a low-detail shell, 4,732
vertices, with its tyres), `ambulance_mid` and `ambulance_hi` (174,231 vertices, 31 meshes, 425
bones), plus damage parts (`ambulance_dmg_bonnet_01`…) and mods (`ambulance2_antennaset1`…).

- **Rigid parts:** meshes that follow one bone per vertex store blend index format 0 with no
  element size in slot 8 and no weights (vice-lens reports a byte). On `ambulance_hi` it is one byte
  per vertex in some meshes and two in others: the gap to the next stream is the vertex count
  (4,708 for 4,706 vertices) or twice it (36,276 for 18,138), and the word does not say which. Read
  that way, every group of vertices sits at its bone: doors, door cards, mirrors, window winders,
  seats, steering wheel, pedals, sun visors and wipers (bone 424); no door bone carries a vertex
  further from its hinge than the door is long (1.62 m), where reading two bytes as one put the
  body's vertices up to 6.9 m away. The indices count the skeleton's bones; the model's bit set
  (`+0x28`, `+0x14` bones) marks other bones and is not a palette for them.
- **Wheels** are not in the vehicle: the game keeps a library of rims (`rim_uni_steel_001`,
  `rim_serv911_01`, `rim_motorbike_bicycle_001`…) and tyres (`tyre_car_001`, `tyre_truck_001`…),
  each with `_hi` and `_mid`, in levels.rpf. A rim is modelled 1 m across and 0.5 m wide around the
  X axis (`rim_serv911_01_hi`: ±0.25, ±0.5, ±0.5), a tyre to fit it (`tyre_car_001_hi`: 1.58 m
  across), each with a 15-bone rig named for the left front wheel (`wheel_lf_link`, `rim_scale_lf`,
  `wheel_width_mover_lf`…): the game sizes them through those bones. Which rim and tyre a vehicle
  gets is not in any metadata Angel9 reads (data.rpf's vehicle list keeps its fields in maps, type
  0x71, not decoded); Angel9 sizes the tyre to the shell's tyre (the ambulance's: 0.40 m radius) and
  places it on each `wheel_lf`/`wheel_rr`/`wheel_lm1`/`wheel_f` bone, turned half a turn on the right.
- **Hinges:** `door_dside_f`, `door_pside_r`, `door_extra_1`…, `bonnet` and `boot` sit at their
  hinge (the front door at its front edge, the bonnet at its rear edge), rotation identity at rest.
  `door_droop_*` bones are their parents.
- **Paint:** common.rpf's `palette_indexed_recipe_tints_array.xml` lists recipes per vehicle
  (`AMBULANCE_BRAND_…`) with `short_array` palettes; not decoded.

## Scripts

Checked on the full install (2026-12-01): `script.rpf` (4.3 MB) and
`pack/story000/story000_script.rpf` (78 MB). Only plain header fields are read; the tables of
contents and the names are encrypted and are not read. Sources: rage9-re for the script data and
the object graph (checked here); SixNG facts only for the protected files.

- **Archives of archives (verified).** The outer header's u32 at `+0x0C` is the length of its
  trailer, the last bytes of the file (the encrypted names). Its entries are nested RPF9 archives,
  each on a 4 KiB boundary with its own header: `+0x04` the end of its table of contents, `+0x0C`
  its trailer length, u16 `+0x20` a level (3 on the outer ones; 5, 6 or 7 nested), u32 `+0x24` its
  entry count. A nested archive's trailer follows its last file, 16-byte aligned.

  | Archive | Nested at | Files | What they are |
  |---|---|---|---|
  | script.rpf | 0x1000 | 2 | 1 protected (331,728 B at 0x2010), the object graph (zlib, 0x53000) |
  | | 0xC4000 | 1,012 | script-data trees (PSIN) |
  | story000_script.rpf | 0x1000 | 13 | protected |
  | | 0x18000 | 745 | protected (49 MB) |
  | | 0x3127000 | 2,309 | PSIN files of other schemas (the scan finds 2,314 pieces) |
  | | 0x4A37000 | 1 | protected (199,421 B) |

- **Files (verified).** Each starts on a 4 KiB boundary: zlib files right on it; protected files on
  it or 16 bytes after it, after a 16-byte prefix that is zero for most (3 of the 745 have a few
  bytes there and start later in the page). A file ends where zero padding reaches the next boundary.
- **Protected files: the compiled scripts.** 760 by the headers (13 + 745 + 1 in
  story000_script.rpf, 1 in script.rpf). Angel9 finds 758: two files in story000_script.rpf end
  exactly where the next begins, so each shows with its neighbour (12 of 13 and 744 of 745).
  - What they are not: no zlib or raw deflate start in their first 64 bytes, and not Brotli.
  - Their bytes are near-random (7.996 bits per byte) but not uniform (χ² 1,844 over the 331,728
    bytes in script.rpf). Some plain zlib streams sit inside them: one at 0x4AFFC0 in
    story000_script.rpf inflates to 44 KB of 0x88-byte records with `0x50000000` pointers before
    it breaks.
  - Their first two bytes take only 31 values over 689 files, and files that share them share more
    of their first bytes: a keyed transform over similar headers.
  - SixNG (facts only) reads them through the game's own decryption (a block cipher for tables of
    contents, a stream cipher for file data, with keys in the game executable). It then undoes an
    instruction transform whose constants also come from the executable, and finds resource
    type 0x59 with an object-oriented stack machine's code.
  - Angel9 does not decrypt them: that needs the game's key material. It lists them, shows their
    bytes as stored, and says so.
  - Unknown: their names, which nested archive holds what (the 13-file and the 1-file archives may
    hold something other than scripts), and anything inside them.
- **Script data (verified).** All 1,012 PSIN files of script.rpf's second nested archive have a
  root record of struct `0xDE396FE2`. It holds five `{u32 count, u32 capacity, u64 pointer}` arrays:
  attributes (`0x749DBB9E`), strings (`0x5C2411E5`), vectors (`0xD54B8545`), 64-bit hashes
  (`0x4880F687`) and nodes (`0x2260B8BE`), as rage9-re describes them.
  - Angel9 takes the field offsets from each file's own schema.
  - Every index is in range, and every node is reached from the root by first-child and
    next-sibling links, with parent links that agree.
  - Totals: 20,379 nodes, 63,288 attributes (13,257 vector, 20,005 hash), 7,929 vectors. Read in about
    100 ms.
  - A node: u32 tag, u16 parent, first child, next sibling and previous sibling, u16 first
    attribute, u8 attribute count.
  - An attribute: u32 name, u32 joaat of the value as written, u32 value or index, u8 kind.
    Kinds: 0 string index (none in the retail files), 1 vector index, 2 float, 3 integer,
    4 boolean, 5 hash.
  - Headings are radians (−5.88 to 6.28).
  - New: a hash value's 64-bit pool entry is the asset key (Murmur3 x64-128, seed 0, first half)
    of the same lower-case name as its joaat. This holds for 813 of the 815 values whose name is
    known; the other two are joaat collisions.
  - So values can be matched to models, pool textures and other entries by key. For example, one
    tree's `Weapon` value is the asset key of a texture in `ui/ttdb_ui`.
  - Names: 29,871 of 103,672 hashed tags, attribute names and values are named, with the name lists
    and the words in `ScriptNames.cs`. Examples: `ROOT`, `Item`, `state`, `SET`, `ID`, `Name`,
    `Type`, `flags`, `heading`, `position`, `VAL`, `PRIORITY`, `Weapon`, `BAR`, `large`, `Default`.
  - Places: 7,905 nodes have a world position: a vector named `position`, or failing that the
    first other vector at least 1 m from 0, 0. Most are placements with a heading, as rage-tools-vi
    found.
  - The trees' top tags (`0x724C181C`, `0xCFB934C4` with a `Name`) and most `Name` values are not
    named yet. `SET` nodes are sets of items with positions, not interior entity sets.
- **Object graph (verified).** One zlib file in script.rpf's first nested archive (2,702,384 bytes,
  42 chunks).
  - Layout: a 0x28-byte header that is zero but for the record count at `+0x14` (30,683), the
    offset table, then records that tile the rest.
  - Records: 10,294 arrays (type 0x14, element sizes 4 to 128) and 66 other types.
  - Pointers: 30,200 tagged ones (`0x71717171` high half), none pointing nowhere, none shared.
  - Trees: 483, up to 10 records deep.
  - It holds no strings, and its types and root ids are unnamed hashes.
- **story000_script.rpf's PSIN files** (2,309) use other schemas (root structs such as
  `0xF4FC446B`). The generic PSIN reader decodes all of them; what they mean is not worked out.
- **Interior entity sets:** no script data names them. Which ones scripts switch on would be in the
  compiled scripts, so it is not known.

## Names

- joaat: schema names (structs, fields, enum values) are hashed **as written**; data values
  in **lower case** (P). The name dictionary indexes both.
- Asset keys: MurmurHash3 x64-128, seed 0, first half, over the lower-cased name (R). Checked
  here against the published reference digests and four name/key pairs rpf9-explorer bundles.
- Texture name descriptors and the 64-bit entry hashes are covered above. The 32-bit entry
  path hash is unknown (R).
- Name lists live in `%LOCALAPPDATA%\Angel9\names` (one name per line, or `.tsv` rows of a hash,
  a tab and names separated by `|`); harvesting collects
  identifiers and paths from text, and zero-terminated strings from binary data.
- Texture names from models (checked on the full game, see above): a material slot's keyed
  descriptor carries both hashes of the name, so a guess can be checked exactly. Angel9 guesses
  from the drawable names using the texture, and keeps only guesses whose joaat and asset key
  both match. The usage index (`TextureUsageIndex`, cached in `%LOCALAPPDATA%\Angel9\usage-cache`
  per archive) adds these names to the app's names.

## Audio and video

- `ADAT` is the AWC audio container (`TADA` when big-endian). Codecs: 0 PCM16, 1 ADPCM,
  2 PCM32F, 5 XMA2, 11 Opus. Opus is stored in 2048-byte blocks of `[u16 length][packet]` (O P).
- `KB2` plus a lower-case letter is Bink 2 video (P O).

Checked on the full install (2026-11-27):

- **Storage:** both are stored uncompressed, as they are, at 4 KiB boundaries after 16 zero
  bytes. movies.rpf holds Bink 2 (`KB2n`) and audio.rpf AWC containers, so carving zlib finds
  none of them.
- **Bink 2 header:** u32 at +4 is the file size less 8. Then follow the frames (+8), the largest
  frame's size (+12), the width (+20), the height (+24), the frame rate as numerator and
  denominator (+28, +32), the video flags (+0x24) and the audio track count (+0x28).
- **movies.rpf (`angel9 video stats`):** 515 videos, 425,440 frames, 3 h 56 min. Revisions `n` (505)
  and `j` (10); every one at 30/1 fps. Sizes: 1280×720 (246), 1920×1080 (130), 720×1280 (67),
  512×512, 1024×1024, 2560×1440 (14), one 3840×2160, and odd sizes such as 1407×1600. Flags
  0x00040013 (441), 0x00040012, 0x00140012, 0x00100012, 0x00140013, 0x00000012; bit 0x00100000
  (an alpha plane, as bink2-decoder's spec says) in 40. Audio tracks: none in 319, one in 165,
  two in 30, four in 1, at 48 kHz with flags 0x7000 (227 tracks) or 0x3000 (2).
- **Bink 2 decoding** (`angel9 video check --frames 0`, 2026-11-27). Angel9's own decoder
  (`Formats/Media/Bink2`) was written with bink2-decoder's spec and code as the reference.
  - **Coverage:** every frame of all 515 videos (425,440 frames) decodes without an error: both
    revisions (n and j), every size, and the alpha videos. All 3,332,196 slices end where the
    slice table says, with 0–3 bytes of padding. No RAD output was available to compare with, so
    that slice sync and the frames looked at are the evidence.
  - **Frames looked at:** first, last and deep in long inter runs at 720p, 1080p (1,700 frames
    after its only keyframe), 1440p, 4K, 720×1280, 1635×720 and 2048×468, and KB2j. All were
    clean, with no block edges, colour cast or drift.
  - **Frame index:** frames + 1 u32 entries; bit 0 marks a keyframe, the rest is the file offset
    (as the reference says). Keyframe spacing: median 150 frames, longest 875; 280 of the 515
    videos have a single keyframe.
  - **Colour:** BT.601 at full range, with chroma centred in each 2×2 block, upsampled
    bilinearly and centred on 128.5. The reference fitted this against RAD's output (44.6 dB),
    and limited range came out clearly worse there.
  - **Alpha** (inferred here; not in the reference and not checked against RAD): frame flag
    0x80000 means the frame codes no alpha plane. The plane is then filled with the frame flags'
    top byte (0xFF or 0x00 in these files). This fixed the only 4 videos that failed: their
    slices now end in step, and the masks look right (a white flash, a fade in from transparent,
    and two mirrored wipes). Every other fill tried gave macroblock-shaped garbage.
  - **Audio:** all 229 tracks (Bink Audio DCT) decode. Each track is as long as its video, and
    every packet is its stated size; the last packet's size cuts the final block short. Levels are
    about −12 to −23 dBFS, and one track is silent (identical packets of zero coefficients). None
    was listened to.
  - **Not supported, or never run on real data:** the RDFT audio codec and the float revisions
    a/d/f (none in the game); Bink Audio version 1, since the KB2j videos have no sound.
  - **Speed** (decode and conversion to BGRA, ms per frame, median / p95, a 12-core desktop CPU, Release):
    1280×720 0.86 / 1.14, 1920×1080 1.56 / 2.23, 2560×1440 3.06 / 4.56, 3840×2160 8.87 / 10.97.
    Every size plays in real time; steady state allocates about 9 bytes per frame.
  - **Seeking** decodes from the keyframe before the target: median 19 ms over 1,545 seeks, p95
    97 ms, worst 1.27 s (545 frames after a keyframe at 1440p). Seeking to the middle of the
    longest single-keyframe video (1080p, 3,382 frames) takes 1.13 s.
- **AWC header:** magic, then u32 flags, stream count and header length.
  - Flag bit 16 adds a u16 per stream (the index of its first chunk), bit 21 adds stream count + 1 u32s, and bit 22 adds one u32.
  - Then follows one u32 per stream (id in 29 bits, chunk count in 3), and one u64 per chunk (type in 8 bits, size in 28, offset in 28 from the container's start) (O).
  - The header length ends exactly where the chunk table ends. The container ends where its furthest chunk ends.
- **audio.rpf (`angel9 audio stats`):** 7,160 containers (flags 0xFF250001 3,008, 0xFF020001 2,071,
  0xFF210001 1,271, 0xFF610001 810); 1,606,241 stream rows, 1,169,175 distinct ids.
  - Codecs of plain streams: Opus 1,598,051, **XMA2 1,818**, PCM float 227, PCM16 19. No ADPCM.
  - The XMA2 streams are in 151 containers, all mono at about 32 kHz (1,812 at 32,000 Hz, 6 at
    32,007–32,040). Their data is 2 KiB XMA packets, each with a valid packet header (14–16
    frames, first frame at bit 0, metadata 1); they decode (see **XMA2** below).
  - 3,008 containers hold a multi-channel stream (chunk 0x48), with 3,116 channel rows between
    them, all Opus. These are what AWC_from_RPF9_Extractor counts as "3,008 containers, 3,116 streams".
- **Chunk types seen:**
  - `0x55`: the data.
  - `0x76`: the format, 32 bytes:
    - samples of all channels together (u32) at +0, a loop point (−1) at +4, and the sample rate (u16) at +8;
    - samples of one channel at +12, which equals +0 for mono and is half of it for stereo;
    - the codec at +28 (11 = Opus) and the channels at +29.
  - For Opus the sample counts are at 48 kHz, whatever the rate at +8 says. That rate is the source's (32 kHz for most speech), as in an Ogg Opus header. A speech stream stated as 128,640 samples at 32 kHz had 136 packets of 20 ms: 2.72 s, not 4.02 s.
  - `0x48` (stream format) marks a multi-channel sound (music, ambience, podcasts, talk):
    - u32 superblock count, u32 superblock size (0x80000), u32 channel count;
    - then 16 bytes per channel: id, samples, headroom (i16), rate (u16), codec (u8), **channels
      (u8)** and 2 more bytes. The channel byte is 1 or 2: 2,488 of the 3,116 rows are stereo, and
      every packet of a stereo row has its stereo flag set. The samples count both channels of a
      stereo row (which is why 148 rows seemed to state twice their length, and songs showed
      twice as long, before this was known).
    - Each channel also has a row in the stream table, with few or no chunks of its own. The
      multi-channel stream's own id is often 0.
    - The parent's data is cut into superblocks. Each starts with a directory: per channel 24
      bytes (a 0xFFFFFFFF marker, a block count, a skip count, a sample count and two zero words,
      counting samples of all the channel's channels), then per channel a u32 per block giving the
      sample (from the stream's start, of all its channels) where the block starts; padded to 2 KiB.
    - Then follow each channel's 2 KiB Opus blocks, in channel order (O).
    - **A channel's packets run on as one Opus stream from superblock to superblock.** Decoding
      straight through, a join looks like any other point (an extrapolation-error ratio of 0.76
      at 496 joins against 0.77 at 1,193 random points); resetting the decoder at each superblock
      gives 22.8 at the joins. No packet is repeated across a join. The skip count is non-zero
      where a channel's blocks start that many samples before the superblock's.
  - `0xA3` (seek table): per 2 KiB block the sample (of all channels) it starts at, and one more
    entry for the end (0, 23,040, 48,000, 62,400 for three blocks). For XMA2 it differs: one
    entry per packet and none for the end, each 512 × the index of the packet's first frame.
  - `0xBD` (markers): 16-byte records of a u32 type hash, a u32 value, a u32 sample and u32 flags.
    420,168 streams have them. `joaat("trackid")` (0xA6D93246; 1,042 markers on 906 channel rows)
    carries a float track number; 5 rows carry two or more (DJ mixes).
  - `0x36` (peaks in GTA V) holds about one u16 per 4,096–5,000 samples; not used.
  - Also seen: `0xB2` and `0x5C` (about 415,000 each), `0x5A`, `0xD9` and `0x68`.
- **Decoding** (`angel9 audio check`, Concentus, 2026-11-27): all 3,116 channel rows (101 hours)
  decode without error to their stated length, at 214× real time per thread; so do 3,000 plain
  streams spread over the archive (1,601,413 Opus and PCM streams; XMA2 is below).
  Seeking to a block (restarting the decoder 80 ms early) lands on the exact sample: in 251 seeks
  the best-matching offset was 0. While the decoder settles, the level differs from decoding
  straight through by a median of 0.3% (worst 6.6%) over the first 4,096 frames.
- **XMA2** (`angel9 audio xma`, 2026-12-01). Angel9's own decoder (`Formats/Media/Xma`) was
  written from facts. FFmpeg's xma/wmapro code is LGPL, so it was read for understanding, not
  ported. All of the following holds for all 1,818 streams: 49,956 packets, 832,026 frames, 221 minutes.
  - **Packets:** a 32-bit big-endian header gives the frame count (6 bits: the frames that *start*
    in the packet), the bit offset of the first frame after the header (15 bits), a metadata
    field (3 bits, always 1 here) and a packet skip (8 bits, always 0 here). In the game, frames
    never cross packets: each packet ends with padding of all 1s. The trailer bit says "no
    more frames in this packet" exactly once per packet.
  - **Frames:** each starts with its length in bits (15 bits) and decodes to 512 samples. The
    WMA Pro coding of every one of the 832,026 frames ends exactly 2 bits before its stated
    length: one unused bit, then the trailer bit. It is a check as strict as Bink 2's slices.
  - **Length and delay:** every stream's first frame has a start skip of 512. Last frames have end
    skips of 0, 128, 256 or 384 (and 127, 255 or 383 in 6 streams). Output sample 0 is decoded
    sample 576 (512 + 64), as FFmpeg and vgmstream also count. The stated count equals frames ×
    512 + 128 − 512 − end skip in 521 streams; in the other 1,297 it is 1–127 samples more.
    Angel9 trims to the stated count, and no stream runs short of it.
  - **Bands:** the 6 streams stated at 32,007–32,040 Hz read only with the 44.1 kHz band layout
    (0 bad frames, against 70–428 bad frames with the 32 kHz bands), as FFmpeg's rate classes have it.
  - **What they are:** mostly not speech. 481 are exactly 12.0 s of steady sound below about
    200 Hz (engine or ambience loops); the short ones include dialogue. Median energy below 4 kHz
    is 98.9%. 31,157 samples in 125 streams lie beyond ±1 (up to +4.6 dBFS); FFmpeg gives the
    same values, and WAV export clamps them.
  - **Against FFmpeg 9.1** (its LGPL xma2 decoder, run once as a reference, never
    shipped): all 1,818 streams match at lag 0, with max |difference| 4.8e-7 and mean 2.3e-8
    (mean |sample| 0.18). FFmpeg's output runs 0–127 samples longer: it trims the end its own way.
    A separate spot check of 60 random streams (15.0 million samples) agreed.
  - **Seeking** (decoding from the packet before the target, pre-rolled): 9,090 seeks were
    bit-identical to decoding straight through. Speed is about 1,250–1,450× real time per thread.
  - **Tables:** the decoder's constant tables (Huffman codes for scale factors and coefficients,
    run and level tables, vector tables, critical frequencies) are constants of the format.
    Their only public copies are in FFmpeg (`libavcodec/wmaprodata.h`, LGPL) and Microsoft's
    code; Angel9 carries their values as data, as with BCPack's tables (THIRD-PARTY-NOTICES.md).
    All seven code tables are complete prefix codes.
- **Opus data:** in 2,200 streams checked, every 2 KiB block walked cleanly as `[u16 length][packet]`, zero-padded.
  Wrapped in Ogg Opus pages (RFC 7845), they make files that common players open.
- **The audio config:** the zlib entries before the first AWC container are seven metadata files
  (64 KiB zlib blocks; a block that does not shrink is stored as it is, between compressed ones).
  - Layout (as AWC_from_RPF9_Extractor reads it, checked here): u32 version, u32 data length,
    u32 magic 0x045A88EA, the objects; then two blocks (u32 length and bytes), the index (u32
    count, then a name hash and an offset from +8 per object), three u32 arrays, and the reference
    table (u32 count, then a name hash and a u32 per entry). Objects refer to each other by
    position in the reference table; an object's first byte is its type.
  - The game-object file has 86,715 objects; 143 are stations (type 16). A station lists its
    track lists (u32 count at +60, a reference every 12 bytes from +64). A track list (type 17)
    has its category's reference at +8, a reference at +68, and a count at +72 with references
    from +76. A track (type 15) names its sound at +12 and a title object at +16 (type 12: the
    text at +12, an artist count at +96 and artist references from +100, 8 bytes apart; an
    artist, type 7, has its name at +5).
  - The sound file holds the track sounds: a wrapper (type 8) whose last reference leads to a
    "simple sound" (type 12) ending in the bank hash, the stream hash, two bytes, a count and that
    many references. The stream hash's low 29 bits are the stream id.
  - Track list categories are `joaat("radio_track_category_<kind>")` (music, advert, ident,
    dj_banter…); the talk stations' lists use other hashes, not known.
- **Text tables:** besides the rows and the string heap, a table has a block of type 0x101: a hash
  map in groups of 16 control bytes (0x80 empty, else the key's low 7 bits) and 16 entries of 16
  bytes (u32 key, u32 0, u8 1, then the row as a u32 at +11). The key is the joaat of the string's
  label: a station object's name hash gives its display name (`radio_flash_fm` → "Flash FM").
  - The song table, keyed `joaat("<n>s")` (title) and `joaat("<n>a")` (artist), is in 13 language
    copies in data.rpf, typed as metadata by the scan. It names 876 songs.
  - Its rows showed a parsing bug, now fixed: a block pointer (block number in the low 20 bits,
    offset above) whose offset is 0x500–0x6FF reads like a flat 0x5xxxxxxx address, so every
    table whose strings run past 1,280 bytes failed to read. `MetaDocument.Resolve` now falls back
    to the block form; 14,481 text tables read (most of the newly readable ones were typed as
    metadata at scan time and stay so until rescanned).
- **Names** (`angel9 audio names`, 3 s, then cached): 2,693 of the 3,116 channel rows (86.4%) get a
  name. 871 of them get a title (songs from TRACKID and the song table; podcast episodes; talk-show
  parts by the stream-name pattern `<prefix>_<show>_ep<e>_pt<p>`); the others their station and
  kind (advert, ident, DJ banter). 24 stations have names and tracks. Of all 1.17 million stream
  ids, 2,333 are named: speech (DJ lines, dialogue) keeps its hashes.

## Map placements

Read by `src/Angel9.Formats/World` and `angel9 world`. Sources: **V** = vice-lens
`docs/formats.md`, **S** = 0x52504639 `docs/placement-resources.md`, **G** = GTA6-Asset-Info
(GPL, facts only). Everything here was checked on the full install on 2026-11-27 unless it says
otherwise; `angel9 world stats` prints every figure quoted.

**Where.** 0DRP metadata resources whose block list holds a `CMapData` block (a map file, in
world space) or a `CMapTypes` block (archetype definitions and interiors) (V S G). Placements
are in levels.rpf, story000.rpf and shared_minigame000.rpf; packs.rpf and core_restofworld.rpf
add a few archetype definitions. 172,380 such resources among 281,126 metadata resources. The
block list lies in the first zlib block for all but 23,283, so most are recognised without
decoding the rest.

**Schemas.** Each map resource carries its own schema, and every struct and field Angel9 reads is
found in it by name: the case-sensitive joaat of the GTA V names (`CMapData`, `CEntityDef`,
`CBaseArchetypeDef`, `CMloInstanceDef`, `CMloArchetypeDef`, `CMloEntitySet`,
`rage__fwInstancedMapData`, `rage__fwPropInstanceListDef` and its `__InstanceData`,
`rage__fwGrassInstanceListDef`; fields `position`, `rotation`, `archetypeName`, `lodLevel`,
`parentIndex`, `parentInstance`, `entities`, `archetypes` and so on) (G). The offsets below are
what the schemas say; the readers look them up rather than assume them.

**References** in records are `(offset << 20) | block`, blocks numbered from 1 (G). Read that way
first, every reference in the map resources resolved.

**Storage quirks** (new here):

- 12,288 map resources keep their graphics part as plain bytes right after the system part, not
  as a zlib stream, so carving does not find it (S). Angel9 reads it from the end of the last
  system block, rounded up to 16 bytes, for as many bytes as the blocks need.
- 334 have a page map counting two system blocks, of which only the first is a zlib stream. The
  second is plain bytes filling the gap up to the next zlib stream. In 111 of them a graphics part
  follows, and it is that next zlib stream: 99.9% of its prop instances fall in their batches'
  boxes, as elsewhere. Reading both brought every count below to the reported one.

**Map file** (`CMapData`, 0x460 bytes): `name` +0x08, `name64` +0x10, `parent64` +0x28, map group
(unnamed, `65876a4d`) +0x48, `regionCode` +0x50, `parent` +0x68, `flags` +0x80, `contentFlags`
+0x84, streaming and entity extents +0x90…+0xC0, `entities` +0xD0 (an array of pointers to
`CEntityDef` and `CMloInstanceDef` records, in LOD slot order), `instancedData` +0x140 (prop
batches at +0x08 and grass batches at +0x18 inside it) (G).

**Entity** (`CEntityDef`, 0x90 bytes; S, G and V agree where they overlap):

| Offset | Type | Field |
|---|---|---|
| +0x08 | u64 | unnamed hash (`1b60404d`) |
| +0x10 | vec4 | `rotation`: the **inverse** of the entity's rotation |
| +0x20 | u64 | unnamed (`c8a7b90a`); not a GUID (S) |
| +0x28 | array | `extensions` |
| +0x38 | vec3 | `position`: world, Z up, metres |
| +0x44 | hash | `archetypeName`: joaat of the model name |
| +0x48 | u32 | `flags` (not decoded) |
| +0x54, +0x58 | f32 | `scaleXY`, `scaleZ` |
| +0x5C, +0x5E | s16 | `parentIndex` (a LOD slot), `parentInstance` (−1, or an instance of the batch in that slot) |
| +0x60, +0x64 | f32 | `lodDist` (−1: the archetype's), `childLodDist` |
| +0x68 | u32 | `numChildren` |
| +0x7C, +0x7E, +0x7F | u8 | `priorityLevel`, `lodLevel` (0 HD, 1 LOD, 2–4 SLOD1–3, 5 orphan HD, 6 SLOD4), `parentDep` (G's name) |

- **Counts:** 2,281,852 entity records in all, exactly S's raw total. levels.rpf has 2,250,729,
  story000 10,784 and shared_minigame000 20,339, as S gives them. Of them, 1,704,032 are placed by
  map files, 540,665 are in interior definitions, 39,622 are in entity groups (`35abc248`; nothing
  places them, so they are only counted) and 123 are referred to by nothing.
- **Rotations:** all 2,244,697 read have unit length (±0.001). That the stored quaternion is the
  inverse is **confirmed** two ways. A map file's stored box around its entities is rebuilt from
  their archetypes' boxes better with the rotation inverted in 3,656 files, and better as stored
  in 221 (1,565 fit alike). And an entity whose LOD parent is a batch instance matches the
  instance's rotation only once inverted in 946,647 cases, only as stored in 15.
- **Interior placements** (`CMloInstanceDef`, 0x250 bytes: the entity record, then `groupId`,
  `floorId`, `defaultEntitySets`, `numExitPortals`, `MLOInstflags`) store their rotation **as it
  is**, not inverted (G). Each of 1,888 placements that is turned like a map entity at the same
  spot matches that entity's world rotation as stored; none matches inverted.

**Prop batches** (`rage__fwPropInstanceListDef`, 0x170 bytes): the entity record, then
`InstanceList` +0x90 and `BatchAABB` +0xA0 (min and max as vec4) (G). levels.rpf has 708,007
batches with 24,886,643 instances (S: 708,007 and 24,886,645; G: 24,880,278); all archives
716,157 batches with 26,597,324 instances.

**Prop instance** (0x40 bytes):

- Three vec4s. In each, x, y and z are where one of the model's axes goes, scaled, and w is one
  component of the world translation. **New:** the vec4s are the turned axes (a row-vector
  matrix), not the matrix rows G describes. Rebuilding each batch's box from its instances'
  archetype boxes fits this reading in 489,349 batches and the transposed one in none (95,761 fit
  alike). Read this way, every one of the 26.6 million is a rotation times a positive scale per axis.
- The translation is in **world space**, not relative to the batch's position as S says: 99.97%
  of translations lie within 1 m of the batch's box.
- In the records looked at, +0x30 held one over the XY scale and +0x38 one over the Z scale; not
  checked on every record. `Tint` +0x34 (S G).

**Grass** (`rage__fwGrassInstanceListDef`, 0x1A0 bytes) is counted into the world index from
each batch's `InstanceList` count: levels.rpf has 202,144 batches and 219,484,361 instances
(S: the same); all archives 208,240 and 225,564,921, in 57,651 map files. The Map reads the
instances of the files near the camera (`GrassReader`, `GrassField`). Checked on the full
install on 2026-12-01, from each resource's own schema:

- **Batch.** `BatchAABB` +0x80 (min, max as vec4), `ScaleRange` +0xA0 (vec3; x the smallest and
  y the largest size, e.g. 0.75–1.25, 1–1, 0.15–0.58; z seen 0), `LodFadeStartDist` +0xB8,
  `OrientToTerrain` +0xC0 (1.0 in every batch looked at), `InstanceList` +0x178 (array of
  `InstanceData`, in the graphics part). The batch also has `position` +0x38 and `lodDist` +0x60
  like an entity; in a one-instance batch `position` is that instance's.
- **`InstanceData`** (16 bytes): `Position` +0 (u16 × 3, fractions of the box: min + v / 65535 ×
  (max − min)), `NormalX` +6 and `NormalY` +7 (u8), `Color` +8 (u8 × 3, RGB), `Scale` +0xB (u8,
  a size between the scale range's ends: x + v / 255 × (y − x)), two unnamed bytes +0xC and
  +0xD (`2a728d38`, `ba36796d`) and an unnamed u16 +0xE (`fc426f96`).
- **Checks.** In three districts (82, 77 and 125 map files), every batch read lines up with the
  index's batch of the same order (archetype and box), and the instances' heights sit on the
  height map (median 0.4 to 1.3 m above it, 47–85% within 2 m; the map's cells are 10 m wide
  and 2.2 m high). Colours look like ground (`445b16`, `974828`). Batches with LOD distances
  over 600 m (imposters such as `ip_slod_imposter`, sea-floor cover) are left out of drawing.
- **Not settled.** `NormalX`/`NormalY` read as −1…1 stay under 0.2 even on ground steeper than
  37°, and do not match the height map's slope better than an upright normal does, so they are
  not the ground's normal in that reading; Angel9 draws grass upright and turns each instance by
  a hash. The colour is read but not used. A few one-instance batches (3–8 per district) have a
  reference that leads nowhere; the index still counts their instance.

**Archetype** (`CBaseArchetypeDef`, 0xB8 bytes): `lodDist` +0x38, `bbMin` and `bbMax`
+0x40/+0x4C, `bsCentre` +0x58, `bsRadius` +0x64, `flags` +0x68, `hdTextureDist` +0x70, unnamed
hash (`66d9cb52`) +0x74, `name` +0x78, `clipDictionary` +0x7C, `physicsDictionary` +0x80,
`assetType` +0x84, `assetName` +0x88, unnamed hash (`96b4753e`) +0x8C, `extensions` +0x90.
`CTimeArchetypeDef` (0xC0 bytes) and `CMloArchetypeDef` (0x220 bytes) begin the same way.

- The name is at +0x78 by the schema (G gives +0x74). +0x74 holds the same hash in 99.7% of
  distinct definitions, and `assetName` in all but a few.
- **Not found:** which field is the texture dictionary. Neither `textureDictionary` nor
  `drawableDictionary` is a field name in these schemas. +0x8C is non-zero in 541 definitions and
  names no model; it may be a dictionary, which is not checked.
- 1,358,103 records: levels.rpf has 1,341,211, of which 27 are `CTimeArchetypeDef` and 1,706
  `CMloArchetypeDef`, leaving 1,339,478 `CBaseArchetypeDef` (S: 1,339,478). There are 308,116
  different definitions of 291,164 names; the index keeps each different definition once.

**Interiors** (G V): 1,706 interior definitions (`CMloArchetypeDef`), whose `entities` and whose
entity sets' `entities` point to entity records around the interior's origin. There are 2,590
placements, and every one finds its definition by `archetypeName`. Angel9 places each interior's
own entities and the entity sets its placement lists in `defaultEntitySets` (7,760 named, all
found): 605,070 entities in the world. Which other sets the game turns on is not known.

**LOD links** (G's rules; the results are new):

- Every map file naming a `parent` (27,151) finds it by name hash. **Not reproduced:** the "about
  785 parent hashes that do not resolve" reported elsewhere; here none fails.
- An entity's `parentIndex` is a slot in the parent file: its entities, then its prop batches.
  8,491 entity parents in named parent files resolve by slot, all one LOD rung up.
- For files that name no parent (11,863 with LOD children), the parent file is inferred: the one
  whose entity at the children's slot is one rung up, has children and holds them in its bounding
  sphere (G's rule, simplified). 207,304 of 215,236 such parents resolve (96.3%). On 149 files
  that do name their parent, the rule picked that file in 127 (85%).
- `parentInstance` ≥ 0 (1,067,585 entities): the parent is that instance of the batch in that
  slot of another file, found standing on the entity. All 1,067,585 resolve within 1 m.
- Over the 215,795 links between entities, every parent is exactly one rung coarser, 99.80% of
  children stand inside the parent's bounding sphere, and 99.38% have a LOD distance no larger
  than the parent's `childLodDist`.

**Models.** An archetype's model is the drawable whose name hashes to the archetype name: a lone
drawable or fragment, by the name the scan read from it, or an entry of a drawable dictionary,
by its stored name hash (V). Across all archives there are 271,969 model entries with 342,642
name hashes. 98.99% of distinct archetype definitions and 99.74% of the 2,309,102 entities in
world space find their model, as do all SLOD2–4 entities. Names come only from the models'
contents; the encrypted archive index is not read.

**Drawing distances** (how the Map draws them; V's rule, checked here by looking at the result):

- An entity is drawn up to its LOD distance (its own, or its archetype's where it says −1), and
  not within its `childLodDist` when it has LOD children: they are drawn there instead. HD
  entities' LOD distances are 80–170 m (median 130), LOD 450 m, SLOD1 1 km, SLOD2 2 km, SLOD3
  4 km, SLOD4 20 km; children's distances match their parents' `childLodDist` (above).
- 1,067,071 batch props stand in for entities (an entity's `parentInstance`); such a prop is
  not drawn within the largest LOD distance of the entities it stands for (median 60 m).
- Batches carry no near distance. A batch's coarser rungs are separate batches at the same spots:
  `<name>` (HD) and `<name>_imposter` (LOD), `<name>_batchlod` (LOD) and `<name>_batch_slod`
  (SLOD1). Of 1,608 sampled LOD and SLOD1 batches that stand in for no entity, 1,044 have a prop
  within 0.5 m of a finer batch's prop (HD → LOD 701, LOD → SLOD1 315); the coarser rung's LOD
  distance is 89–887 m above the finer one's (median 280). So a rung is drawn from the finer
  rung's LOD distance on. The 564 unmatched ones (`prop_am_books_01a_batchlod` and the like)
  have no finer batch at their spot; what replaces them close up is not known.
- At the densest 512 m square (−768, 1280) this chooses about 3,400–4,800 entities and 115,000–
  167,000 props of 6,000–9,000 models.
- **Hand-over (fixed 2026-11-27).** A stand-in stays drawn until the rung below it (its LOD
  children within their distances) has loaded. What a stand-in in view waits for must load even
  when nothing draws it (a middle rung its own children replace) or it is out of view, and a
  middle rung handed over through stays loaded. Before, neither was loaded: an SLOD4 hill
  (`n01_w01_n04_w04_slod4`, radius 1.46 km) waited for SLOD3 children that were never drawn,
  so never loaded, and stayed drawn through the streets as grey smudges. Stand-ins out of view
  load nothing (they are culled; a turn brings their rung in within a second or so). In all
  five busy districts the stand-ins held in view after loading are 0 (before the fix: 466 in
  district 1, 359–587 in the others), with
  0.75–1.36 GiB on the GPU. A first fix that waited for every finer descendant around the
  camera cost 2.3 GiB for district 1; this one costs 1.2 GiB.

**Prop tint.** The u32 at instance `+0x34` (S) holds 0xFF in its top byte on many batches and 0
or small numbers on others. On the untextured boxes of `_batch_slod` rungs (`prop_box_regiontint_batch_slod`)
the low three bytes look like building colours; read as 0xAARRGGBB they tint those boxes
plausibly. The byte order is a guess, not checked against the game.

**Not verified or not known:** entity and archetype flags; the fields G and S leave unnamed;
whether +0x30 and +0x38 of every instance are inverse scales; the texture dictionary field;
which entity sets are on besides the defaults; LOD links inside interiors; and the 7,279 prop
instances more than 1 m outside their batch box (V suggests a different record layout).

## Lights

Read by `src/Angel9.Formats/World/WorldLights.cs`. Sources: **G** = GTA6-Asset-Info
`formats/15-lights.md` (GPL, facts only). Checked on the full install on 2026-11-27.

- **Where.** Light extensions `CExtensionDefLightEffect` (joaat match, 0x50 bytes) hang in the
  `extensions` array of archetypes (`CBaseArchetypeDef` +0x90) and of map entities
  (`CEntityDef` +0x28) (G). In levels.rpf, 8,576 metadata resources hold the struct; the block
  table in a resource's first zlib block says so, so only those are read in full (14 s for the
  whole game; cached in `world-cache\*.e9lights`).
- **Extension.** `offsetPosition` +0x10 (zero in practice), and two arrays of `CLightAttrDef`
  (0x2A0 bytes) by value: `instances` +0x20 and an unnamed one (`c4e96a00`) +0x30 (G).
- **Light** (`CLightAttrDef`; names are the joaat of GTA V's `CLightAttr` members, found in each
  resource's schema): `posn` +0x12C (3 floats, in the owner's space), `intensity` +0x138,
  `flags` +0x140, `timeFlags` +0x144, `falloff` +0x148 (metres), `falloffExponent` +0x14C,
  `direction` +0x1A0, `tangent` +0x1AC, `coneInnerAngle`/`coneOuterAngle` +0x1B8/+0x1BC
  (degrees), `extents` +0x1DC, `colour` +0x288 (u8 × 3), `flashiness` +0x28B, `lightType`
  +0x291 (1 point, 2 spot, 4 capsule, 32 rare). An unnamed vec3 at +0x120 (`30eca388`) is not
  the position: tested against the model boxes it fits no better than `posn`.
- **Hours.** `timeFlags` low 24 bits: bit h set means lit at hour h (G). 125,227 lights are
  `ffffff` (always), 12,816 `e0007f` (19:00–06:00), 2,221 `f0007f`.
- **Bones.** The unnamed u32 at +0x25C (`ca4ba271`) is the bone a light hangs on: the joaat of
  the bone's lower-case name, as the skeleton's bone hashes are. `prop_am_streetlight_01a`'s
  light sits 0.15 m from the origin and points down, on bone 4146, the low 16 bits of
  joaat(`bulb_glass`), a bone at (0, −2.59, 8.61): the lamp's head. Angel9 reads the
  skeletons of the models with bone lights once (with the lights' cache) and places each
  light at its bone's rest position and turn; all 144,872 resolve (2,966 lights on bones).
- **Checks.** 3,401 archetypes and 67,251 entities carry 144,872 lights. Placed by the world's
  entities: 352,612 on exterior entities and 101,082 entities' own (G: 447,756 exterior placed
  lights), 154,232 on other entity kinds. Of the archetype lights on models larger than 1 m,
  80% (22,055 of 27,564) lie within the model's box + 1 m; most of the rest are meant to shine
  outside it (a UFO light 20 m up, disco balls, decal lights). 16,226 lights hang on 0.1 m
  light-holder models (`*_lp`), spread over their room at ceiling height. No prop batch's
  archetype has lights.
- **Far lights.** `CMapData` +0x290 `DistantLODLightsSOA` (struct `793441f4`, 0x138 bytes):
  parallel arrays `position` (a 12-byte vec3 struct, `e2cbcfd4`), an unnamed u32 colour
  (`94720dec`, 0xRRGGBB in its low bytes), `intensity`, `hash`, `lightType`, `flags`, …, and a
  `category` byte. `LODLightsSOA` +0x1F0 (struct `87ac4538`) holds `direction`, `falloff`,
  `falloffExponent`, `timeAndStateFlags` (u8), the cone angles and `tangent`. 494,918 far
  lights in 2,873 files (G: 492,298), across x −10,341…4,715, y −8,325…10,260, z −53…825;
  categories 0 (383,426), 1 (71,553), 2 (39,939). Sampled positions sit at lamp heights
  (8 m) along streets. What `timeAndStateFlags` holds is not known; Angel9 lights them all at
  night.

## Water

Read by `src/Angel9.Formats/World/WaterMap.cs`. Found and checked on the full install on
2026-11-27; the 2D raster, `world query` and the height map facts G gives were used to check it.

- **Where.** One PSIN file in levels.rpf (offset `0x11BB2FE000`, 117,016 bytes, checksum
  matches) whose blocks are `WaterQuad` and `WaterData` (joaat). No other metadata resource of
  about 265,000 in nine archives has these structs. common.rpf's content list names
  `platform:/LEVELS/americas/WATER` as the `WATER_FILE`; that it is this file is inferred.
  Angel9 looks at that offset first, then at any PSIN entry whose first block holds the struct
  hash, and caches the quads (`world-cache\*.e9water`).
- **`WaterData`** (0x100): `WaterQuads` +0xE0, an array of 2,629 `WaterQuad`.
- **`WaterQuad`** (0x2C): s16 `minX`, `minY`, `maxX`, `maxY` at +0…+6 (whole metres, in that
  order); u8 `a1`–`a4` +8 (GTA V's per-corner values, not checked); f32 `slope` +0x10 and
  `offset` +0x14 (always 0, so every quad is flat); f32 `z` +0x18; u8 `Type` +0x1C; bools
  `IsInvisible`, `HasLimitedDepth`, `NoStencil` +0x28…+0x2A (always false).
- **`Type`:** 0 the whole rectangle; 1–4 a right triangle with its right angle at the SW, NW,
  NE or SE corner. Shown by which sides neighbouring quads share and by which half of each
  triangle is wet on the height map.
- **What it holds:** 1,748 sea quads at z = 0.3 m (999 km²) and 881 lakes, ponds and lagoons at
  226 heights from −4.7 to 184.6 m (5 km²). Extent x −19,456…11,264, y −17,408…17,408. Sea
  quads also reach under beaches and low waterfront land (about 3.4 km² of ground above 2.5 m),
  so the 2D map paints land on top and the 3D view lets the terrain hide them.
- **Not in the quads:** rivers, canals, reservoirs, pools and fountains are map models whose
  materials draw in the water bucket (6), e.g. `*_water_*_rvr` (956) and `*_pool_water_*`
  (1,290). Their colour maps are not found; Angel9 draws them with its water shader.

## Height map

Read by `src/Angel9.Formats/World/HeightMap.cs`. Found and checked on the full install on
2026-12-01.

- **Where.** One entry in common.rpf at `0x16E000` starting with the magic `MHIU`. Angel9
  looks there first, then at any unknown or zlib entry starting so, and caches the file
  (`world-cache\*.e9height`).
- **Header** (44 bytes): `MHIU`, u16 version 1, u16 width 2048, u16 height 2048, u16 0, then
  floats min (−13,000, −9,000, −50) and max (7,000, 11,000, 500), an i32 data length (the file
  less the header) and a u32 checksum (not checked).
- **Rows.** A table of `height` entries of 8 bytes: u16 first land column, u16 land cells, i32
  offset; a row's cell at column x is byte `offset + x` of the cells after the table. Rows
  run from the south and columns from the west. A cell is 1 byte: height = min.z + v × (max.z −
  min.z) / 255 (2.2 m steps); outside a row's run is water.
- **Checks.** Of 20,000 detailed entities picked at random (19,139 over land), 77% sit within
  5 m of the height there with rows from the south and columns from the west; read from the
  north 32%, with columns from the east 36%. 1,194,048 of the 4.2 million cells are land;
  cells are 9.77 m across.

## Timecycle

Found and read on the full install on 2026-11-27; its colours are used by "Game's sky colours"
(see below).

- **Where.** Plain XML entries in common.rpf (as in GTA V): 27 files with root
  `timecycle_keyframe_data version="2.000000"` between `0x37A000` and `0x42A000`, e.g.
  `W_SUNNY` at `0x41C000`; `time_data` at `0x1B1000` gives the 13 keyframe hours (0, 4, 5, 6, 7,
  9, 12, 16, 18, 19, 20, 21, 22); `CContentsOfWeatherXmlFile` at `0x207000` lists 25 weather
  files (`COMMON:/DATA/TIMECYCLE/W_<NAME>.XML`), 168 weather types and the default cycle
  (SUNNY, then HIGHPRESSURE).
- **Layout.** Each file has a GLOBAL and an URBAN region of 1,142 variables, each 13 floats,
  one per keyframe. Every variable line of the 25 listed files has exactly 13 values.
- **The sky is physical.** Constant variables are a textbook Earth atmosphere (planet radius
  6,360 km, Rayleigh and Mie scattering, ozone, sun illuminance about 100,000). The per-hour
  colour variables (`light_dir_col`, `sky_scattering_sun_col`, `ambient_sky_color_mult`, …) are
  multipliers on that model, mostly 1 by day; there is no zenith, horizon or fog colour per
  hour, and no sun direction (its override is off and the vector a placeholder).
- **The atmosphere's constants** are the standard Earth ones (Hillaire 2020) up to one factor per
  term: `sky_new_ray_scattering_col` 0.1598 0.3738 0.9131 is (5.802, 13.558, 33.1)·10⁻³/km ×
  0.0276, `sky_new_ozo_extinction_col` 0.3262 0.9434 0.0427 is (0.650, 1.881, 0.085)·10⁻³/km ×
  0.502, the Mie colours 0.5767 grey; density heights 8 and 1.2 km, ozone a tent from 10 to 40
  km peaking at 25. The absolute scales are not in the data.
- **What Angel9 uses.** The timing: Sunny's sun intensity is 0 at 22:00 and 04:00 and 0.5 at
  05:00 and 20:00, and its sun tint is warm at 06:00–07:00 and 18:00–20:00, which a midsummer
  sun path at about 26° N with the clock an hour ahead gives (sunrise about 06:10, sunset about
  19:50). And, with "Game's sky colours" (`Timecycle`, `GameSky`), the colours: single
  scattering through that atmosphere (the standard scales for its colours) for the upper sky
  and the horizon away from and towards the sun, plus the sky's average light scattered once
  more and scaled by `sky_new_intensity_multiscattering` × (1 + `sky_new_multiscattering_extra_boost`);
  sunlight through the air for the main light, and the sky integrated over the dome for the
  ambient. Then the hour's tints: `sky_scattering_sun_col` and
  `sky_scattering_sun_intensity_multiplier` on the sunlit sky, `sky_scattering_moon_col`,
  `sky_moon_col` and `sky_scattering_moon_intensity_multiplier` on the moonlit sky (moonlight
  1 lux against 100,000), `sky_scattering_sky_col` on the sky, `light_dir_col` on the main
  light and `ambient_sky_color_mult` on the ambient. The keyframes are blended linearly (the
  easing named in `time_data` is not applied). Only the colours are taken: each colour is
  scaled to Angel9's own brightness for the hour (`SkyModel`), since the game's exposure (−11
  to 32 EV by `postfx_exposure_min`/`max`) and light units are not known. Not used: the URBAN
  region, the other weathers, `local_atmosphere_fog_density` (0.0002–0.0007, unit unknown; as
  per-metre haze it washes dawn and dusk out) and the fill ambient colour.

## Collisions

Read by `src/Angel9.Formats/Physics` and `angel9 bounds`. Sources: **G** = GTA6-Asset-Info
`formats/13-collision.md` (GPL, facts only), **S** = 0x52504639 `docs/coverage.md` (MIT). Checked
on the full install on 2026-11-27; `angel9 bounds stats <archive>` prints every figure quoted.

**Where.** The physics bounds are the unnamed resources of levels.rpf (G): 88,719 of the 89,500
resources the scan could not name there, plus 2,989 in story000.rpf and 491 in
shared_minigame000.rpf. None in packs, data or the rest-of-world packs. That is 92,199 in all,
exactly S's count of `zbn` slots. The `*_bvh4` archives hold something else (see Ray-tracing BVHs).

**Root and children** (G, checked). A bound starts as every resource does (a zero u64, the page
map at `+0x08`), then:

| Offset | Meaning |
|---|---|
| `+0x10` | u8 type: 6 composite (every root seen), 5 BVH geometry (every child seen) |
| `+0x14` | f32 radius |
| `+0x20`, `+0x30` | box max, box min (3 × f32); `+0x2C` f32 margin 0.005 |
| `+0x40`, `+0x50` | centre, centre of gravity |
| composite `+0x70` | pointers to the children |
| composite `+0x78`, `+0x80` | child transforms, 0x40 bytes each (three axis rows, then a translation row); both point at the same table, and every one seen is identity |
| composite `+0x88` | 16 bytes of flags per child (collision type and include masks in GTA V; unread) |
| composite `+0x98`, `+0x9A` | u16 child count, twice; `+0x9C` is 5 whatever the count |
| geometry `+0x88` | polygons, 16 bytes each |
| geometry `+0x90`, `+0xA0` | quantum and centre: a vertex is s16 × 3 × quantum + centre |
| geometry `+0xB0` | vertices; `+0xD0` u32 vertex count, `+0xD4` u32 polygon count |
| geometry `+0xF0` | materials, 8 bytes each: u16 surface id, then flag bytes (unread); `+0x120` u8 count |
| geometry `+0x118` | u8 material index per polygon |
| geometry `+0x130` | BVH summary: `+0x50` the nodes, `+0x58` u32 node count |

**Polygons** (G, checked). The kind is byte 3:

- 0 triangle: u16 corners at `+4`, `+6`, `+8` (the top bit of the first is a flag), i16 neighbours at `+10`.
- 1 sphere: u16 centre at `+0`, f32 radius at `+4`.
- 2 capsule: u16 ends at `+0` and `+8`, f32 radius at `+4`.
- 3 box: four u16 corners at `+4`, no two opposite; the other four mirror through their centre.
- 4 cylinder: as a capsule.

Over the whole of levels.rpf: 485,843,595 triangles, 12,248,961 boxes, 4,339,140 capsules,
1,209,757 cylinders and 10,578 spheres, and no unknown kind. Every box's eight corners and every
round shape lie within 5 cm of its geometry's box, and so does every vertex.

**BVH** (G, checked). 16-byte nodes in preorder:

- six s16 for the box (min, then max), mapped onto the geometry's box as min + (q + 32768) / 65535 × size;
- then, for a leaf, u16 first polygon and u16 polygon count;
- or, for an inner node, u16 span (the nodes in its subtree) and 0.

In all 182,043 geometries of levels.rpf the leaves cover every polygon exactly once (345.6
million nodes).

**Vertices after the stream** (G, checked). Some bounds count two system blocks, of which only
the first is a zlib stream: 1,563 in levels.rpf, 78 in story000 and 8 in the minigame pack. The
second (the vertices) is stored as it is, up to the next stream. Read that way, as 0DRP metadata
is (see Map placements → Storage quirks), all of them decode.

**Surface ids** (G's formula, checked). id = 18 + ELF(name) mod 32749, over the material's name as
the game's material list writes it (upper case).

- The list is in common.rpf, cut into pieces the scan finds as text. Its first piece is not a
  zlib stream, so the base terrain materials cannot be read there.
- Angel9 hashes every `<name>` it can read (479 names), and adds 33 names G reports (`DEFAULT` and
  the `TERRAIN_*` materials). A name is used only for an id the game's bounds use.
- Of the 398 ids in levels.rpf, 240 are named that way, naming 78.1% of its polygons.
- The reported names land on the most used unnamed ids, far more often than chance:
  `TERRAIN_SAND_WET` 0x2EA2 (3.7%), `TERRAIN_GRASS_LUSH` 0x5DEF, `DEFAULT` 0x317B and 30 more.
- The second most used id, 0x3053 (10.6% of polygons, rock faces by the look of them), has no known name.

**Where a bound goes.** 85,904 of levels.rpf's bounds lie in world space (their box is far from
the origin) and are drawn where they are. 2,815 sit around the origin: they belong to a model and
are placed with it. Which model is not known, as the resource holds no name, so the map leaves
them out; the Model tab shows them.

**Coverage.** levels.rpf 88,698 of 88,719 decode (99.98%), story000.rpf 2,986 of 2,989,
shared_minigame000.rpf all 491. The 24 that do not end before their page map: their first block
points past itself and no second stream follows (not looked into).

**Fragments** (`.#ft`) are reported to carry their own bounds (G: colliders at fragment `+0x28`).
Angel9 does not read them yet.

## Navmeshes

Read by `src/Angel9.Formats/Navigation/NavMesh.cs` and `angel9 navmesh`. Sources: **G** =
GTA6-Asset-Info `formats/14-navmesh.md` (GPL, facts only), **V** = vice-lens `docs/formats.md`
(MIT). Checked on the full install on 2026-11-27 unless it says otherwise.

**Where.** navmeshes.rpf holds 27,644 tiles among its 55,126 unnamed resources (S counts 27,644
`znv` slots). Its other resources are not decoded:

- 9,625 0DRP metadata resources (G: a point graph);
- 27,482 other resources with a tile-like header (an area id at `+0x34`, a grid of 128 or 1,024
  at `+0x28`), which may be cover or climbing data.

**Header** (G, checked):

| Offset | Meaning |
|---|---|
| `+0x10` | u32 content flags |
| `+0x14` | u32 version 0x00010015 |
| `+0x20` | a 4×4 transform (identity) |
| `+0x60` | the tile's size (128, 128, height) |
| `+0x70`, `+0x80`, `+0x88` | the vertex, index and edge lists |
| `+0x90` | u32 index count |
| `+0x98` | the polygon list |
| `+0xA0` | the sector tree; its first 0x20 bytes are the tile's box |
| `+0xC0` | u32 vertex count, polygon count, area id, total bytes |

**Lists** (G, checked). A header holds the item count at `+0x08`, a pointer to its parts at
`+0x10` and the part count at `+0x20`. Each part is a pointer and a u32 count (16 bytes), filled
up to 16 KiB pages (1,365 edges or 372 polygons a part).

**Where a tile lies** (new). The area id is `y × 512 + x`, on a grid of 128 m tiles that starts at
(−32768, −32768). The sector tree's box agrees on every tile placed in the world. A vertex is the
tile's corner + u16 / 65535 × size (G).

**Polygons** (44 bytes; G gives the first three fields):

- `+0x00` the area id again;
- `+0x04` first index << 4 | corner count;
- `+0x08` a word: bits 0, 3 and 7 seen, bit 7 on 98% of sea polygons;
- `+0x0C` the box of the cells it covers, as six i16 in whole metres (min x, max x, min y, max y,
  min z, max z); every polygon's corners lie in it;
- `+0x18` the flags (below);
- `+0x1C`, `+0x20`, `+0x24` look like packed numbers (unread).

Of 124.8 million polygons, 3.19 million have two corners: seams 4 m long on the tile's border
(128 of them on a sea tile), not surfaces.

**Edges** (12 bytes, one per index entry, new). Each holds the area id of the polygon across, its
index (the low half of the second word; the high half is 0xFFFF on most), and a third word.

- 455.5 million edges name a polygon of the same tile: all are in range, and 99.3% lead back.
- 31.1 million name none.
- None name another tile, so how tiles join is not known.

**Polygon flags** (`+0x18`, new). What each kind is was worked out on 6.1 million polygons (every
20th tile), against the road graph and the sea, not from any source:

| Bit | Shown as | Evidence |
|---|---|---|
| 19 | Water | 99.7% of these polygons are at sea level (against 30% of all), 14 m² on average |
| 17, 18 | Water's edge | 93% at sea level |
| 13 | Road | 48% lie on a road's centre line (within 4 m), against 4.7% of all (G: road) |
| 8 | Wide road pieces | 55% on a road's centre line, 12.7 m² on average (G: squares along roads) |
| 27 | Beside roads | 42% lie 4–12 m from a road's centre line, against 12.5% (G: shoulders); pavement, likely |
| 11, 15 | Steep | 61% slope more than about 40° (against 5%) |
| 12 | Open ground | 1.3 million, never steep (G: most open ground) |
| 25 | Small pieces | 1.4 million, 0.6 m² on average, off roads; meaning unknown (G: blobs) |

On the 2D map at 1 m per pixel the road polygons lie under the road graph's lines and the water
polygons fill the rivers, which bears this out. V names pavement, water and interior flags without
giving bits; no interior flag was found.

**Content flags** (`+0x10`):

- 9 (18,791 tiles) and 11 (5,507) are the main tiles.
- 3 (3,149) and 1 (35) are further copies at areas a main tile already has: 3,163 tiles share an
  area with another, and the copies checked were identical sea tiles.
- 7 (161) and 69 (1) are vehicles' navmeshes (bit 4 set): a few metres across, area id 0, in their
  own space.

The map draws one tile per area, and no vehicle navmeshes.

**Coverage.** All 27,644 tiles decode; 24,480 distinct areas.

## Roads (path nodes)

Read by `src/Angel9.Formats/Navigation/RoadGraph.cs` and `angel9 paths`. Source: **G** =
GTA6-Asset-Info `formats/16-roads.md` (GPL, facts only). Checked on the full install on 2026-11-27.

**Where.** Two 0DRP metadata resources in levels.rpf (G): one holds the node records (struct
0x0C69A100, 60 bytes; one block of 63,808), the other the link records (0x0F2DA4C2, 20 bytes;
145,518). Two more hold junctions (0xEBA8AEBB, with entrances and turn paths) and a table
0x527CE554; neither is read. Each is a few megabytes and lists its block types in its first
block, so they are found among the 6,938 metadata resources of levels.rpf over 1 MiB by their
first block alone.

**Fields** are read by name hash from the resources' own schema. The node's core struct
(0xA2A107F9, 52 bytes) holds:

- the position (vec3);
- a 51-bit flag set (8 bytes at `+0x0C`);
- the node's own address (u16 area, u16 index): area 0 and the node's index, in every node;
- two more addresses;
- the street name hash;
- a half-float speed limit (m/s);
- two enums (the road class at `+0x2B`);
- u8 link count and density.

After the core struct comes the index of the node's first link (`+0x38`). A link holds the
target address, a u16 length in metres, u8 lanes each way, and an 11-bit flag set.

**Checked:**

- 63,808 nodes and 145,518 links (G's counts); every link's target is a node; 4 links have no link back.
- 91% of stored lengths are within 1.5 m of the distance between the nodes; the median link is 11.5 m.
- 403 street name hashes.
- G's node flags match exactly where checked: junction (bit 4) 10,775 nodes, stop (29) 4,412,
  yield (30) 124, tunnel (5) 180, elevated (41) 3,255.
- The last two nodes are placeholders (x is NaN, no flags); they are left out of what is drawn and exported.

## Ray-tracing BVHs (`*_bvh4` archives)

core_bvh4.rpf (293,938 resources, 7.7 GB) and shared_minigame000_bvh4.rpf (1,318) hold GPU
ray-tracing acceleration structures, not collision. Their content definition lists them beside
PS5 `bvh8` archives for the same maps, and the game ships `XboxBvhBuilder.dll`. Per G they are
"dehydrated": over 90% of their bytes are zero, and the GPU builds them from the models at run time.

- A root seen here: `+0x10` u32 1, `+0x20` the graphics part, `+0x40` a 64-bit key (perhaps the
  model's asset key; not checked), a 3×3 matrix, `+0xA0` the graphics size.
- Other roots are dictionaries of five keyed entries.

Angel9 types every resource of these archives as a ray-tracing BVH and decodes none.
story000_bvh4.rpf holds only 4 XML files.

## FBX (what Angel9 writes)

Not a game format: what `Models/Fbx` writes, and from which facts. The binary layout is Blender's
published description (code.blender.org, 2013) and what Blender's exporter writes (GPL, facts
only); see THIRD-PARTY-NOTICES.md.

- **File:** "Kaydara FBX Binary  ", 0x00, 0x1A, 0x00, then the version (7400). Records: end offset,
  value count and values length (u32 each, u64 from 7500), a name length byte and the name, the
  values, the child records, and a 13-byte (25 from 7500) null record after children, after a record
  with no values or children, and after AnimationStack and AnimationLayer. The top level ends with a
  null record and the footer: 16 id bytes, 4 zero bytes, zero padding to 16 bytes, the version,
  120 zero bytes and 16 fixed bytes. FileId and CreationTime hold the fixed values Blender's exporter
  uses so that Autodesk's reader accepts the footer.
- **Values:** `C` bool, `Y` i16, `I` i32, `F` f32, `D` f64, `L` i64, `S` string (u32 length), `R` raw
  bytes, and arrays `b i l f d` (count, encoding, byte length; encoding 1 is zlib). Angel9 packs arrays
  over 128 bytes.
- **Scene:** Y-up (UpAxis 1, FrontAxis 2, CoordAxis 0, all positive) and UnitScaleFactor 100 (a unit
  is a metre), turned from the game's Z-up as GLB is: (x, y, z) becomes (x, z, −y). Object names are
  `name\0\x01Class`. Each mesh is a `Model` ("Mesh") holding a `Geometry`: control points, triangles
  in `PolygonVertexIndex` (the last corner complemented), normals by vertex, texture coordinates and
  colours by polygon vertex with an index (v flipped up), and one material for the whole mesh.
- **Materials and textures:** a phong `Material` per material; a `Texture` and a `Video` per map,
  connected to the material's `DiffuseColor` or `NormalMap`; the PNG is the video's `Content`, or in
  batch jobs the shared file the texture names. Normal maps are turned to the OpenGL style.
- **Skeleton and skin:** a `LimbNode` model per bone with its rest pose as `Lcl Translation`,
  `Lcl Rotation` (XYZ Euler degrees, X applied first) and `Lcl Scaling`; several roots go under one
  `Null`. Each skinned mesh has a `Skin` deformer with a `Cluster` per bone it uses: the vertex
  indexes and weights (all of a vertex's influences, summing to 1), `TransformLink` (the bone's
  bind matrix, the stored inverse bind inverted) and `Transform` (its inverse, the mesh being at
  the origin). A `BindPose` lists the meshes and bones.
- **Clip:** one `AnimationStack` and `AnimationLayer`; for each bone the clip moves, curve nodes on
  `Lcl Rotation`, `Lcl Translation` and `Lcl Scaling` with a curve per axis, keyed at 30 frames a
  second (46,186,158,000 ticks a second), linear, Euler angles kept continuous between keys.
- **Checked:** Angel9's own reader reads the files back (tests, and from the full game the poodle with a
  clip and a model of a map area). **Not checked:** no other program has opened them.
