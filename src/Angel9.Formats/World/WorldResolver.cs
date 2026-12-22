using System.Numerics;

namespace Angel9.Formats.World;

public static partial class WorldIndexBuilder
{
    /// <summary>
    /// Ties the records together once everything is read: archetypes and their models, interiors
    /// placed into the world, map file parents, LOD parents (named, inferred, and batch instances),
    /// then measures how well each link holds.
    /// </summary>
    private sealed class Resolver(
        MapFile[] mapFiles,
        List<WorldEntity> entities,
        List<PropBatch> batches,
        PropInstance[] instances,
        List<ArchetypeDef> archetypes,
        List<InteriorDef> interiors,
        List<WorldEntity> interiorEntities,
        List<InteriorEntitySet> sets,
        List<DrawableRef> drawables,
        StatsBuilder stats)
    {
        private Dictionary<uint, int> _archetypeByHash = [];
        private Dictionary<uint, int> _drawableByHash = [];

        public WorldEntity[] Entities { get; private set; } = [];

        public List<InteriorPlacement> Placements { get; } = [];

        public SpatialGrid? EntityGrid { get; private set; }

        public SpatialGrid? BatchGrid { get; private set; }

        public void Run(List<(int Entity, RawPlacement Raw)> placements, Pass pass, CancellationToken cancellationToken)
        {
            ResolveArchetypes(pass);
            PlaceInteriors(placements);
            Entities = [.. entities];
            for (int i = 0; i < Entities.Length; i++)
            {
                ref WorldEntity entity = ref Entities[i];
                entity.Archetype = _archetypeByHash.GetValueOrDefault(entity.ArchetypeHash, -1);
                entity.Radius = RadiusOf(entity);
            }

            PropBatch[] batchArray = [.. batches];
            for (int i = 0; i < batchArray.Length; i++)
            {
                batchArray[i].Archetype = _archetypeByHash.GetValueOrDefault(batchArray[i].ArchetypeHash, -1);
            }

            batches.Clear();
            batches.AddRange(batchArray);

            cancellationToken.ThrowIfCancellationRequested();
            EntityGrid = WorldData.GridOfEntities(Entities);
            BatchGrid = WorldData.GridOfBatches(batchArray);

            ResolveMapParents();
            cancellationToken.ThrowIfCancellationRequested();
            ResolveNamedParents();
            ResolveInferredParents(cancellationToken);
            ResolveInstanceParents(batchArray, cancellationToken);
            CheckLodTree();
            CheckRotations(batchArray);
            CountDrawables();
        }

        private void ResolveArchetypes(Pass pass)
        {
            _archetypeByHash = new Dictionary<uint, int>(archetypes.Count);
            for (int i = 0; i < archetypes.Count; i++)
            {
                _archetypeByHash.TryAdd(archetypes[i].NameHash, i);
            }

            _drawableByHash = DrawableCatalogue.Lookup(drawables);
            int withDrawable = 0;
            var distinctWith = new HashSet<uint>();
            for (int i = 0; i < archetypes.Count; i++)
            {
                ArchetypeDef archetype = archetypes[i];
                archetype.Drawable = _drawableByHash.GetValueOrDefault(archetype.NameHash, -1);
                archetypes[i] = archetype;
                if (archetype.Drawable >= 0)
                {
                    withDrawable++;
                    distinctWith.Add(archetype.NameHash);
                }
            }

            int base64 = archetypes.Count(a => a.Kind == ArchetypeKind.Base);
            stats.Add("models.entries", pass.Models, "Model entries (drawables, fragments, dictionaries)");
            stats.Add("models.unnamed", pass.UnnamedModels, "Models without a name from their content");
            stats.Add("models.unreadable", pass.UnreadableModels, "Drawable dictionaries whose name table could not be read");
            stats.Add("models.names", _drawableByHash.Count, "Distinct model name hashes found");
            stats.Add("archetypes.withModel", withDrawable, "Archetype records whose model was found");
            stats.Add("archetypes.withModelPercent", Percent(withDrawable, archetypes.Count), "% of archetype records with a model");
            stats.Add("archetypes.distinctWithModel", distinctWith.Count, "Distinct archetype names with a model");
            stats.Add("archetypes.base", base64, "Archetypes of kind CBaseArchetypeDef");
            stats.Add("archetypes.hash74IsName", archetypes.Count(a => a.Hash74 == a.NameHash), "Archetypes whose +0x74 hash equals the name");
            stats.Add("archetypes.assetIsName", archetypes.Count(a => a.AssetName == a.NameHash), "Archetypes whose assetName equals the name");
            stats.Add("archetypes.hash8CSet", archetypes.Count(a => a.Hash8C != 0), "Archetypes with a non-zero +0x8C hash");
            stats.Add("archetypes.hash8CIsModel", archetypes.Count(a => a.Hash8C != 0 && _drawableByHash.ContainsKey(a.Hash8C)), "… of which name a model");
        }

        private void PlaceInteriors(List<(int Entity, RawPlacement Raw)> raws)
        {
            var interiorByHash = new Dictionary<uint, int>();
            for (int i = 0; i < interiors.Count; i++)
            {
                interiorByHash.TryAdd(interiors[i].NameHash, i);
            }

            int resolved = 0, setsPlaced = 0, setsNamed = 0;
            foreach ((int entityIndex, RawPlacement raw) in raws)
            {
                WorldEntity placement = entities[entityIndex];
                int interior = interiorByHash.GetValueOrDefault(placement.ArchetypeHash, -1);
                var record = new InteriorPlacement
                {
                    Entity = entityIndex,
                    Interior = interior,
                    GroupId = raw.GroupId,
                    FloorId = raw.FloorId,
                    Flags = raw.Flags,
                    ExitPortals = raw.ExitPortals,
                    FirstContent = entities.Count,
                };
                int placementIndex = Placements.Count;
                placement.Interior = placementIndex;
                entities[entityIndex] = placement;
                if (interior >= 0)
                {
                    resolved++;
                    InteriorDef def = interiors[interior];
                    Place(def.FirstEntity, def.EntityCount);
                    for (int s = 0; s < def.EntitySetCount; s++)
                    {
                        InteriorEntitySet set = sets[def.FirstEntitySet + s];
                        if (raw.DefaultEntitySets.Contains(set.NameHash))
                        {
                            Place(set.FirstEntity, set.EntityCount);
                            setsPlaced++;
                        }
                    }

                    setsNamed += raw.DefaultEntitySets.Length;
                }

                record.ContentCount = entities.Count - record.FirstContent;
                Placements.Add(record);

                void Place(int first, int count)
                {
                    for (int k = 0; k < count; k++)
                    {
                        WorldEntity local = interiorEntities[first + k];
                        WorldEntity placed = local;
                        placed.Position = placement.Position + Vector3.Transform(local.Position, placement.Rotation);
                        placed.Rotation = Quaternion.Normalize(Quaternion.Concatenate(local.Rotation, placement.Rotation));
                        placed.Kind = EntityKind.InteriorContent;
                        placed.MapFile = placement.MapFile;
                        placed.Interior = placementIndex;
                        placed.Parent = -1;
                        placed.ParentInstance = -1;
                        entities.Add(placed);
                    }
                }
            }

            stats.Add("interiors.placements", raws.Count, "Interior placements (CMloInstanceDef)");
            stats.Add("interiors.placementsResolved", resolved, "… whose interior definition was found");
            stats.Add("interiors.contentPlaced", Placements.Sum(p => p.ContentCount), "Interior entities placed into the world");
            stats.Add("interiors.defaultSetsNamed", setsNamed, "Default entity sets the placements name");
            stats.Add("interiors.defaultSetsPlaced", setsPlaced, "… found and placed");
        }

        private float RadiusOf(in WorldEntity entity)
        {
            if (entity.Archetype < 0)
            {
                return 0;
            }

            ArchetypeDef archetype = archetypes[entity.Archetype];
            float scale = MathF.Max(MathF.Abs(entity.ScaleXY), MathF.Abs(entity.ScaleZ));
            if (!float.IsFinite(scale) || scale <= 0)
            {
                scale = 1;
            }

            float radius = (archetype.SphereCentre.Length() + MathF.Max(0, archetype.SphereRadius)) * scale;
            return float.IsFinite(radius) ? radius : 0;
        }

        private void ResolveMapParents()
        {
            var byName = new Dictionary<uint, int>();
            var byName64 = new Dictionary<ulong, int>();
            for (int i = 0; i < mapFiles.Length; i++)
            {
                if (mapFiles[i].Space == MapSpace.World)
                {
                    byName.TryAdd(mapFiles[i].NameHash, i);
                    if (mapFiles[i].Name64 != 0)
                    {
                        byName64.TryAdd(mapFiles[i].Name64, i);
                    }
                }
            }

            int named = 0, resolved = 0, by64 = 0;
            for (int i = 0; i < mapFiles.Length; i++)
            {
                ref MapFile file = ref mapFiles[i];
                if (file.Space != MapSpace.World || file.ParentHash == 0)
                {
                    continue;
                }

                named++;
                if (byName.TryGetValue(file.ParentHash, out int parent))
                {
                    file.Parent = parent;
                    resolved++;
                }
                else if (file.Parent64 != 0 && byName64.TryGetValue(file.Parent64, out parent))
                {
                    file.Parent = parent;
                    by64++;
                }
            }

            stats.Add("mapFiles.parentNamed", named, "Map files naming a parent file");
            stats.Add("mapFiles.parentResolved", resolved, "… found by its name hash");
            stats.Add("mapFiles.parentResolved64", by64, "… found only by its 64-bit name");
            stats.Add("mapFiles.parentUnresolved", named - resolved - by64, "… not found");
        }

        /// <summary>The LOD rung above (coarser than) a level, or null when it has no parent.</summary>
        private static LodLevel? Up(LodLevel level) => level switch
        {
            LodLevel.Hd => LodLevel.Lod,
            LodLevel.Lod => LodLevel.Slod1,
            LodLevel.Slod1 => LodLevel.Slod2,
            LodLevel.Slod2 => LodLevel.Slod3,
            LodLevel.Slod3 => LodLevel.Slod4,
            _ => null,
        };

        /// <summary>A map entity that names a parent entity by slot (not a batch instance).</summary>
        private bool WantsEntityParent(in WorldEntity e) =>
            e.Kind == EntityKind.Placed && e.ParentSlot >= 0 && e.ParentSlotInstance < 0 && Up(e.LodLevel) is not null;

        private void ResolveNamedParents()
        {
            int wanted = 0, resolved = 0, toBatch = 0, outOfRange = 0;
            foreach (MapFile file in mapFiles)
            {
                if (file.Space != MapSpace.World || file.Parent < 0)
                {
                    continue;
                }

                MapFile parent = mapFiles[file.Parent];
                for (int i = file.FirstEntity; i < file.FirstEntity + file.EntityCount; i++)
                {
                    ref WorldEntity e = ref Entities[i];
                    if (!WantsEntityParent(e))
                    {
                        continue;
                    }

                    wanted++;
                    if (e.ParentSlot < parent.EntityCount)
                    {
                        e.Parent = parent.FirstEntity + e.ParentSlot;
                        resolved++;
                    }
                    else if (e.ParentSlot < parent.EntityCount + parent.BatchCount)
                    {
                        toBatch++;
                    }
                    else
                    {
                        outOfRange++;
                    }
                }
            }

            stats.Add("lod.namedWanted", wanted, "LOD parents wanted in files whose parent file was found");
            stats.Add("lod.namedResolved", resolved, "… resolved by slot");
            stats.Add("lod.namedSlotIsBatch", toBatch, "… whose slot is a prop batch");
            stats.Add("lod.namedOutOfRange", outOfRange, "… whose slot is past the parent file's entries");
        }

        /// <summary>
        /// For map files whose parent file is not named (or not found): the parent file is the one
        /// whose entity at the children's slots is one rung coarser, has children, and holds them in
        /// its bounding sphere. Candidates are found near the children, then each is scored over all
        /// of the file's children (a rule inferred from the files that do name their parent).
        /// </summary>
        private void ResolveInferredParents(CancellationToken cancellationToken)
        {
            int filesWanting = 0, filesChosen = 0, wanted = 0, resolved = 0;
            int checkedNamed = 0, agreedNamed = 0;
            var candidates = new List<int>();
            var votes = new Dictionary<int, int>();
            var children = new List<int>();
            for (int f = 0; f < mapFiles.Length; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MapFile file = mapFiles[f];
                if (file.Space != MapSpace.World)
                {
                    continue;
                }

                children.Clear();
                for (int i = file.FirstEntity; i < file.FirstEntity + file.EntityCount; i++)
                {
                    if (WantsEntityParent(Entities[i]))
                    {
                        children.Add(i);
                    }
                }

                if (children.Count == 0)
                {
                    continue;
                }

                // Files that name their parent check the rule: does it pick the same file?
                bool named = file.Parent >= 0;
                if (named && f % 8 != 0)
                {
                    continue;
                }

                votes.Clear();
                int step = Math.Max(1, children.Count / 16);
                for (int c = 0; c < children.Count; c += step)
                {
                    ref readonly WorldEntity child = ref Entities[children[c]];
                    LodLevel up = Up(child.LodLevel)!.Value;
                    candidates.Clear();
                    const float Reach = 100;
                    EntityGrid!.Candidates(child.Position.X - Reach, child.Position.Y - Reach, child.Position.X + Reach, child.Position.Y + Reach, candidates);
                    foreach (int p in candidates)
                    {
                        ref readonly WorldEntity parent = ref Entities[p];
                        if (parent.Kind == EntityKind.Placed && parent.LodLevel == up && parent.NumChildren > 0 && parent.MapFile != f
                            && p - mapFiles[parent.MapFile].FirstEntity == child.ParentSlot
                            && Vector3.Distance(parent.Position, child.Position) <= parent.Radius + Reach)
                        {
                            votes[parent.MapFile] = votes.GetValueOrDefault(parent.MapFile) + 1;
                        }
                    }
                }

                int best = -1, bestScore = 0;
                foreach (int g in votes.OrderByDescending(v => v.Value).Take(6).Select(v => v.Key))
                {
                    int score = 0;
                    foreach (int c in children)
                    {
                        if (Fits(Entities[c], g))
                        {
                            score++;
                        }
                    }

                    // Ties go to the nearest following file in archive order.
                    if (score > bestScore || (score == bestScore && best >= 0 && Following(f, g) < Following(f, best)))
                    {
                        best = g;
                        bestScore = score;
                    }
                }

                if (named)
                {
                    if (best >= 0)
                    {
                        checkedNamed++;
                        agreedNamed += best == file.Parent ? 1 : 0;
                    }

                    continue;
                }

                filesWanting++;
                wanted += children.Count;
                if (best < 0 || bestScore * 2 < children.Count)
                {
                    continue;
                }

                filesChosen++;
                foreach (int c in children)
                {
                    if (Fits(Entities[c], best))
                    {
                        Entities[c].Parent = mapFiles[best].FirstEntity + Entities[c].ParentSlot;
                        resolved++;
                    }
                }
            }

            stats.Add("lod.inferredFiles", filesWanting, "Map files with LOD children but no parent file named or found");
            stats.Add("lod.inferredFilesChosen", filesChosen, "… whose parent file was inferred");
            stats.Add("lod.inferredWanted", wanted, "LOD parents wanted in those files");
            stats.Add("lod.inferredResolved", resolved, "… resolved through the inferred file");
            stats.Add("lod.inferredCheckedOnNamed", checkedNamed, "Files that name their parent, sampled to check the rule");
            stats.Add("lod.inferredAgreesOnNamed", agreedNamed, "… where the rule picks the named file");

            int Following(int from, int to) => to > from ? to - from : int.MaxValue / 2 + (from - to);
        }

        /// <summary>True if file <paramref name="g"/>'s entity at the child's slot could be its parent.</summary>
        private bool Fits(in WorldEntity child, int g)
        {
            MapFile file = mapFiles[g];
            if (child.ParentSlot >= file.EntityCount)
            {
                return false;
            }

            ref readonly WorldEntity parent = ref Entities[file.FirstEntity + child.ParentSlot];
            return parent.LodLevel == Up(child.LodLevel) && parent.NumChildren > 0
                && Vector3.Distance(parent.Position, child.Position) <= parent.Radius + 10;
        }

        /// <summary>
        /// Entities whose parent is a prop batch instance (parentInstance ≥ 0): the batch in that
        /// slot of some map file, whose instance of that number stands on the entity.
        /// </summary>
        private void ResolveInstanceParents(PropBatch[] batchArray, CancellationToken cancellationToken)
        {
            int wanted = 0, resolved = 0;
            var candidates = new List<int>();
            for (int i = 0; i < Entities.Length; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                ref WorldEntity e = ref Entities[i];
                if (e.Kind != EntityKind.Placed || e.ParentSlotInstance < 0 || e.ParentSlot < 0)
                {
                    continue;
                }

                wanted++;
                candidates.Clear();
                Vector3 p = e.Position;
                BatchGrid!.Candidates(p.X - InstanceParentTolerance, p.Y - InstanceParentTolerance, p.X + InstanceParentTolerance, p.Y + InstanceParentTolerance, candidates);
                float bestDistance = InstanceParentTolerance;
                int best = -1;
                foreach (int b in candidates)
                {
                    ref readonly PropBatch batch = ref batchArray[b];
                    if (batch.Slot != e.ParentSlot || batch.InstanceCount <= e.ParentSlotInstance || batch.MapFile == e.MapFile)
                    {
                        continue;
                    }

                    int instance = batch.FirstInstance + e.ParentSlotInstance;
                    float distance = Vector3.Distance(instances[instance].Position, p);
                    if (distance <= bestDistance)
                    {
                        bestDistance = distance;
                        best = instance;
                    }
                }

                if (best >= 0)
                {
                    e.ParentInstance = best;
                    resolved++;
                }
            }

            stats.Add("lod.instanceWanted", wanted, "Entities whose LOD parent is a prop batch instance");
            stats.Add("lod.instanceResolved", resolved, "… found standing on the entity (within 1 m)");
        }

        /// <summary>Do LOD children sit where their parents say?</summary>
        private void CheckLodTree()
        {
            int links = 0, rungOk = 0, inside = 0, distanceOk = 0, distanceKnown = 0;
            for (int i = 0; i < Entities.Length; i++)
            {
                ref readonly WorldEntity child = ref Entities[i];
                if (child.Parent < 0)
                {
                    continue;
                }

                ref readonly WorldEntity parent = ref Entities[child.Parent];
                links++;
                if (parent.LodLevel == Up(child.LodLevel))
                {
                    rungOk++;
                }

                // Inside the parent's bounding sphere (a metre of slack for rounding).
                if (Vector3.Distance(parent.Position, child.Position) <= parent.Radius + 1)
                {
                    inside++;
                }

                // The child is drawn out to where the parent takes over.
                float childLod = child.LodDistance >= 0 || child.Archetype < 0 ? child.LodDistance : archetypes[child.Archetype].LodDistance;
                if (childLod > 0 && parent.ChildLodDistance > 0)
                {
                    distanceKnown++;
                    if (childLod <= parent.ChildLodDistance * 1.01f + 1)
                    {
                        distanceOk++;
                    }
                }
            }

            stats.Add("lod.links", links, "LOD links between entities");
            stats.Add("lod.rungOk", rungOk, "… whose parent is exactly one rung coarser");
            stats.Add("lod.insideParent", inside, "… whose child stands inside the parent's bounding sphere");
            stats.Add("lod.distanceKnown", distanceKnown, "… where both LOD distances are known");
            stats.Add("lod.distanceOk", distanceOk, "… where the child's LOD distance is within the parent's child LOD distance");
            stats.Add("lod.insideParentPercent", Percent(inside, links), "% of LOD children inside their parent's sphere");
            stats.Add("lod.distanceOkPercent", Percent(distanceOk, distanceKnown), "% of LOD children within the parent's child LOD distance");
        }

        /// <summary>
        /// Checks the claim that entity rotations are stored inverted: an entity whose LOD parent is a
        /// batch instance stands on it, so their rotations should match. The instance's comes from a
        /// full matrix, so it settles which way round the quaternion is.
        /// </summary>
        private void CheckRotations(PropBatch[] batchArray)
        {
            int compared = 0, asWorld = 0, asStored = 0, both = 0;
            foreach (ref readonly WorldEntity e in Entities.AsSpan())
            {
                if (e.ParentInstance < 0)
                {
                    continue;
                }

                Quaternion instance = instances[e.ParentInstance].Rotation;
                bool world = MathF.Abs(Quaternion.Dot(e.Rotation, instance)) > 0.999f;
                bool stored = MathF.Abs(Quaternion.Dot(Quaternion.Conjugate(e.Rotation), instance)) > 0.999f;
                compared++;
                if (world && stored)
                {
                    both++;
                }
                else if (world)
                {
                    asWorld++;
                }
                else if (stored)
                {
                    asStored++;
                }
            }

            stats.Add("rotation.compared", compared, "Entities compared with the batch instance they stand on");
            stats.Add("rotation.inverseMatches", asWorld, "… matching only once the stored rotation is inverted");
            stats.Add("rotation.storedMatches", asStored, "… matching only as stored");
            stats.Add("rotation.eitherMatches", both, "… matching either way (no turn, or a half turn)");

            // Interior placements: compare with a map entity at the same spot (often the building).
            int placementsCompared = 0, placementAsIs = 0, placementInverted = 0;
            var near = new List<int>();
            foreach (InteriorPlacement placement in Placements)
            {
                ref readonly WorldEntity p = ref Entities[placement.Entity];
                near.Clear();
                EntityGrid!.Candidates(p.Position.X - 0.5f, p.Position.Y - 0.5f, p.Position.X + 0.5f, p.Position.Y + 0.5f, near);
                foreach (int n in near)
                {
                    ref readonly WorldEntity other = ref Entities[n];
                    if (other.Kind != EntityKind.Placed || Vector3.Distance(other.Position, p.Position) > 0.05f)
                    {
                        continue;
                    }

                    bool same = MathF.Abs(Quaternion.Dot(other.Rotation, p.Rotation)) > 0.999f;
                    bool inverse = MathF.Abs(Quaternion.Dot(other.Rotation, Quaternion.Conjugate(p.Rotation))) > 0.999f;
                    if (same == inverse)
                    {
                        continue;
                    }

                    placementsCompared++;
                    placementAsIs += same ? 1 : 0;
                    placementInverted += inverse ? 1 : 0;
                    break;
                }
            }

            stats.Add("rotation.interiorCompared", placementsCompared, "Interior placements compared with a map entity at the same spot (turned)");
            stats.Add("rotation.interiorAsStored", placementAsIs, "… matching with the placement's rotation as stored");
            stats.Add("rotation.interiorInverted", placementInverted, "… matching only with it inverted");

            CheckExtents(batchArray);
        }

        /// <summary>
        /// A check of the rotations that does not lean on another reading: a map file stores the box
        /// around its entities, and a batch the box around its instances. Turning each archetype's
        /// box by the rotation as read, and by its inverse, says which fits. Only files and batches
        /// with something turned (not by a quarter or half turn alone) are counted.
        /// </summary>
        private void CheckExtents(PropBatch[] batchArray)
        {
            int files = 0, filesRead = 0, filesInverse = 0, filesTie = 0;
            foreach (MapFile file in mapFiles)
            {
                if (file.Space != MapSpace.World || file.EntityCount is 0 or > 30)
                {
                    continue;
                }

                Box asRead = Box.Empty, inverse = Box.Empty;
                bool usable = true, turned = false;
                for (int i = file.FirstEntity; i < file.FirstEntity + file.EntityCount && usable; i++)
                {
                    ref readonly WorldEntity e = ref Entities[i];
                    usable = e.Kind == EntityKind.Placed && e.Archetype >= 0;
                    if (usable)
                    {
                        ArchetypeDef a = archetypes[e.Archetype];
                        var scale = new Vector3(e.ScaleXY, e.ScaleXY, e.ScaleZ);
                        asRead = asRead.Union(Box.Turned(e.Position, e.Rotation, scale, a.BoundsMin, a.BoundsMax));
                        inverse = inverse.Union(Box.Turned(e.Position, Quaternion.Conjugate(e.Rotation), scale, a.BoundsMin, a.BoundsMax));
                        turned |= IsTurned(e.Rotation);
                    }
                }

                if (usable && turned)
                {
                    Tally(asRead.Error(file.EntitiesMin, file.EntitiesMax), inverse.Error(file.EntitiesMin, file.EntitiesMax), ref files, ref filesRead, ref filesInverse, ref filesTie);
                }
            }

            int boxes = 0, boxesRead = 0, boxesInverse = 0, boxesTie = 0;
            foreach (PropBatch batch in batchArray)
            {
                if (batch.Archetype < 0 || batch.InstanceCount is 0 or > 200)
                {
                    continue;
                }

                ArchetypeDef a = archetypes[batch.Archetype];
                Box asRead = Box.Empty, inverse = Box.Empty;
                bool turned = false;
                for (int k = batch.FirstInstance; k < batch.FirstInstance + batch.InstanceCount; k++)
                {
                    Quaternion q = instances[k].Rotation;
                    asRead = asRead.Union(Box.Turned(instances[k].Position, q, instances[k].Scale, a.BoundsMin, a.BoundsMax));
                    inverse = inverse.Union(Box.Turned(instances[k].Position, Quaternion.Conjugate(q), instances[k].Scale, a.BoundsMin, a.BoundsMax));
                    turned |= IsTurned(q);
                }

                if (turned)
                {
                    Tally(asRead.Error(batch.Min, batch.Max), inverse.Error(batch.Min, batch.Max), ref boxes, ref boxesRead, ref boxesInverse, ref boxesTie);
                }
            }

            stats.Add("rotation.extentsFiles", files, "Map files (≤ 30 entities, some turned) whose stored entity box was rebuilt");
            stats.Add("rotation.extentsFitAsRead", filesRead, "… fitting better with entity rotations as Angel9 reads them (stored inverted)");
            stats.Add("rotation.extentsFitOther", filesInverse, "… fitting better with the stored rotation taken as it is");
            stats.Add("rotation.extentsTie", filesTie, "… fitting both alike");
            stats.Add("rotation.batchBoxes", boxes, "Prop batches (≤ 200 instances, some turned) whose box was rebuilt");
            stats.Add("rotation.batchFitAsRead", boxesRead, "… fitting better with instance rotations as Angel9 reads them");
            stats.Add("rotation.batchFitOther", boxesInverse, "… fitting better with them inverted (the matrix transposed)");
            stats.Add("rotation.batchTie", boxesTie, "… fitting both alike");

            static bool IsTurned(Quaternion q) => MathF.Abs(q.W) is > 0.01f and < 0.99f && MathF.Abs(MathF.Abs(q.W) - 0.7071f) > 0.01f;

            static void Tally(float asRead, float inverse, ref int count, ref int read, ref int other, ref int tie)
            {
                count++;
                if (MathF.Abs(asRead - inverse) < 0.01f)
                {
                    tie++;
                }
                else if (asRead < inverse)
                {
                    read++;
                }
                else
                {
                    other++;
                }
            }
        }

        /// <summary>An axis-aligned box being grown.</summary>
        private readonly record struct Box(Vector3 Min, Vector3 Max)
        {
            public static Box Empty => new(new Vector3(float.MaxValue), new Vector3(float.MinValue));

            public static Box Turned(Vector3 position, Quaternion rotation, Vector3 scale, Vector3 min, Vector3 max)
            {
                Box box = Empty;
                for (int c = 0; c < 8; c++)
                {
                    var corner = new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z);
                    Vector3 p = position + Vector3.Transform(corner * scale, rotation);
                    box = new Box(Vector3.Min(box.Min, p), Vector3.Max(box.Max, p));
                }

                return box;
            }

            public Box Union(Box other) => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));

            public float Error(Vector3 min, Vector3 max)
            {
                Vector3 low = Vector3.Abs(Min - min), high = Vector3.Abs(Max - max);
                return MathF.Max(MathF.Max(MathF.Max(low.X, low.Y), low.Z), MathF.Max(MathF.Max(high.X, high.Y), high.Z));
            }
        }

        private void CountDrawables()
        {
            int world = 0, withArchetype = 0, withModel = 0;
            int[] perLevel = new int[8], perLevelModel = new int[8];
            foreach (ref readonly WorldEntity e in Entities.AsSpan())
            {
                world++;
                bool model = (e.Archetype >= 0 && archetypes[e.Archetype].Drawable >= 0) || _drawableByHash.ContainsKey(e.ArchetypeHash);
                withArchetype += e.Archetype >= 0 ? 1 : 0;
                withModel += model ? 1 : 0;
                int level = Math.Min(7, (int)e.LodLevel);
                perLevel[level]++;
                perLevelModel[level] += model ? 1 : 0;
            }

            stats.Add("entities.world", world, "Entities in world space (map entities, interior placements and contents)");
            stats.Add("entities.withArchetype", withArchetype, "… whose archetype definition was found");
            stats.Add("entities.withModel", withModel, "… whose model was found");
            stats.Add("entities.withModelPercent", Percent(withModel, world), "% of world entities with a model");
            string[] names = ["HD", "LOD", "SLOD1", "SLOD2", "SLOD3", "orphan HD", "SLOD4", "other"];
            for (int level = 0; level < 8; level++)
            {
                if (perLevel[level] > 0)
                {
                    stats.Add($"entities.level{level}", perLevel[level], $"Entities at {names[level]}");
                    stats.Add($"entities.level{level}.withModel", perLevelModel[level], $"… with a model");
                }
            }

            int batchModels = batches.Count(b => _drawableByHash.ContainsKey(b.ArchetypeHash));
            stats.Add("batches.withModel", batchModels, "Prop batches whose model was found");
        }

        private static double Percent(long part, long whole) => whole == 0 ? 0 : Math.Round(part * 100.0 / whole, 2);
    }
}
