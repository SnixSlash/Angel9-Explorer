using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Characters;
using Angel9.Formats.Models;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <summary>A character in the Parts tab's list of those that wear the part shown.</summary>
public sealed class WearerRow(CharacterInfo character)
{
    public CharacterInfo Character { get; } = character;

    public string Name => Character.Name;

    public string Kind => Character.Kind;

    public override string ToString() => $"{Name} ({Kind})";
}

/// <summary>One of a character's whole looks.</summary>
public sealed record LookRow(WardrobeOutfit Outfit, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Something a slot can be: an item of the wardrobe in that slot's category.</summary>
public sealed record SlotOption(WardrobePart Part, string Text)
{
    public override string ToString() => Text;
}

/// <summary>A variant an item can be worn in: base, left or right, sleeves rolled…</summary>
public sealed record VariantOption(uint Variant, string Text)
{
    public override string ToString() => Text;
}

/// <summary>One part of an assembled character: what it is, what it could be instead, and whether it shows.</summary>
public sealed partial class SlotRowViewModel : ObservableObject
{
    private Func<uint, uint, WardrobePart?> _wear;
    private Func<uint, IReadOnlyList<VariantOption>> _variantsOf;
    private bool _ready;

    internal SlotRowViewModel(string category, IReadOnlyList<SlotOption> options, SlotOption selected, IReadOnlyList<VariantOption> variants, VariantOption? variant,
        Func<uint, uint, WardrobePart?> wear, Func<uint, IReadOnlyList<VariantOption>> variantsOf) =>
        Load(category, options, selected, variants, variant, wear, variantsOf);

    /// <summary>
    /// Shows a part in this row, without raising <see cref="Changed"/>. Rows are kept from one
    /// character to the next and loaded again: building a row's controls is what costs.
    /// </summary>
    /// <param name="variants">The selected item's variants, worked out beforehand (it may read another wardrobe).</param>
    /// <param name="wear">An item worn in a variant; may read a wardrobe, so it is called off the UI thread.</param>
    /// <param name="variantsOf">An item's variants; may read a wardrobe, so it is called off the UI thread.</param>
    [MemberNotNull(nameof(_wear), nameof(_variantsOf), nameof(SelectedOption))]
    internal void Load(string category, IReadOnlyList<SlotOption> options, SlotOption selected, IReadOnlyList<VariantOption> variants, VariantOption? variant,
        Func<uint, uint, WardrobePart?> wear, Func<uint, IReadOnlyList<VariantOption>> variantsOf)
    {
        _ready = false;
        _wear = wear;
        _variantsOf = variantsOf;
        Category = category;

        // The lists first, then what is picked in them: a list box drops its pick when its list changes.
        Options = options;
        Variants = variants;
        SelectedOption = selected;
        SelectedVariant = variant;
        IsShown = true;
        Note = string.Empty;
        Listing = Task.CompletedTask;
        _ready = true;
    }

    /// <summary>Something about the slot changed: the assembly is put together again.</summary>
    public event Action? Changed;

    [ObservableProperty]
    public partial string Category { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChoices))]
    public partial IReadOnlyList<SlotOption> Options { get; private set; } = [];

    public bool HasChoices => Options.Count > 1;

    [ObservableProperty]
    public partial SlotOption SelectedOption { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<VariantOption> Variants { get; private set; } = [];

    [ObservableProperty]
    public partial VariantOption? SelectedVariant { get; set; }

    [ObservableProperty]
    public partial bool IsShown { get; set; } = true;

    /// <summary>Why the part is not drawn, if it is not: a hair groom, a missing model.</summary>
    [ObservableProperty]
    public partial string Note { get; set; } = string.Empty;

    public bool HasVariants => Variants.Count > 1;

    /// <summary>The part as worn now: the selected item in the selected variant. May read a wardrobe: call it off the UI thread.</summary>
    public WardrobePart Worn => _wear(SelectedOption.Part.Item, SelectedVariant?.Variant ?? Wardrobe.Base) ?? SelectedOption.Part;

    /// <summary>Finishes when the variants of a newly picked item are listed.</summary>
    public Task Listing { get; private set; } = Task.CompletedTask;

    partial void OnSelectedOptionChanged(SlotOption value)
    {
        if (_ready && value is not null)
        {
            Listing = ListVariantsAsync(value);
        }
    }

    private async Task ListVariantsAsync(SlotOption option)
    {
        IReadOnlyList<VariantOption> variants;
        try
        {
            variants = await Task.Run(() => _variantsOf(option.Part.Item));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            variants = [];
        }

        if (!ReferenceEquals(SelectedOption, option))
        {
            return;
        }

        Variants = variants;
        SelectedVariant = Variants.FirstOrDefault();
        Changed?.Invoke();
    }

    partial void OnVariantsChanged(IReadOnlyList<VariantOption> value) => OnPropertyChanged(nameof(HasVariants));

    partial void OnSelectedVariantChanged(VariantOption? value) => Raise();

    partial void OnIsShownChanged(bool value) => Raise();

    private void Raise()
    {
        if (_ready)
        {
            Changed?.Invoke();
        }
    }
}

/// <summary>
/// The Model tab's Parts tab: a character put together from the parts its wardrobe lists, with
/// a look, each slot's item and variant, and a level of detail to choose; a vehicle with its
/// wheels placed on their bones, its doors opened by a slider, and its levels of detail.
/// </summary>
public sealed partial class ModelPreviewViewModel
{
    private PartLibrary? _library;
    private WardrobeCatalogue? _catalogue;
    private CharacterInfo? _character;
    private Wardrobe? _wardrobe;
    private Model? _assembled;
    private Model? _vehicleBody;
    private string? _vehicleName;
    private string? _wearersOf;
    private IReadOnlyList<Hinge> _hinges = [];
    private int _assemblyVersion;
    private bool _quiet;

    // The last character put together: its skeleton and how many of its bones are the body's.
    private volatile Tuple<Skeleton, int>? _drivenBones;

    /// <summary>
    /// The bones a clip may move on <paramref name="skeleton"/>: on a character put together here,
    /// the body's own (the rigs parts bring rest elsewhere than clips expect) but not its helper
    /// bones (<see cref="ModelAssembly.IsHelperBone"/>); elsewhere all of them.
    /// </summary>
    private Func<int, bool>? DrivenBones(Skeleton skeleton) =>
        _drivenBones is { } driven && ReferenceEquals(driven.Item1, skeleton)
            ? bone => bone < driven.Item2 && !ModelAssembly.IsHelperBone(skeleton.Bones[bone].Name)
            : null;

    /// <summary>The archive the shown model is in, to read the parts of what it belongs to; null when there is none.</summary>
    public Func<(IByteSource Source, ArchiveIndex Index)?>? Archive { get; set; }

    /// <summary>Levels of detail a character or vehicle can be put together at.</summary>
    public static IReadOnlyList<PartDetail> PartDetails { get; } = [PartDetail.High, PartDetail.Medium, PartDetail.Low];

    [ObservableProperty]
    public partial string PartsCaption { get; private set; } = "Show a character's part (a head, a body, clothes) or a vehicle to see it whole.";

    /// <summary>Characters that wear the part shown, their own first.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<WearerRow> Wearers { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<WearerRow> VisibleWearers { get; private set; } = [];

    [ObservableProperty]
    public partial string WearerFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial WearerRow? SelectedWearer { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<LookRow> Looks { get; private set; } = [];

    [ObservableProperty]
    public partial LookRow? SelectedLook { get; set; }

    /// <summary>The parts of the character shown; the rows are kept and loaded again for the next one.</summary>
    public ObservableCollection<SlotRowViewModel> Slots { get; } = [];

    /// <summary>The rows show the character being shown (false while the next one is read).</summary>
    [ObservableProperty]
    public partial bool SlotsReady { get; private set; }

    /// <summary>Finishes when every slot row of the character shown has been added (they come a few a frame).</summary>
    public Task AddingSlots { get; private set; } = Task.CompletedTask;

    // Rows added per frame: the first character's rows build their controls (two lists each),
    // about 6 ms a row the first time; a few a frame keeps the window answering.
    private const int SlotRowsPerFrame = 3;

    // Bumped whenever the slots are shown anew, so rows still being added for older ones stop.
    private int _slotsVersion;

    // What putting the shown character together said about each slot, for rows added after it.
    private string?[] _slotNotes = [];

    [ObservableProperty]
    public partial PartDetail SelectedDetail { get; set; } = PartDetail.High;

    /// <summary>A character is shown put together (not the part alone).</summary>
    [ObservableProperty]
    public partial bool ShowingCharacter { get; private set; }

    [ObservableProperty]
    public partial bool IsVehicle { get; private set; }

    [ObservableProperty]
    public partial PartDetail SelectedVehicleDetail { get; set; } = PartDetail.High;

    [ObservableProperty]
    public partial bool ShowWheels { get; set; } = true;

    [ObservableProperty]
    public partial IReadOnlyList<string> Rims { get; private set; } = [];

    [ObservableProperty]
    public partial string? SelectedRim { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> Tyres { get; private set; } = [];

    [ObservableProperty]
    public partial string? SelectedTyre { get; set; }

    /// <summary>How far the doors, bonnet and boot are open, 0–100.</summary>
    [ObservableProperty]
    public partial double DoorOpening { get; set; }

    [ObservableProperty]
    public partial string VehicleCaption { get; private set; } = string.Empty;

    /// <summary>Moves the model along with the clip's mover instead of playing it in place.</summary>
    [ObservableProperty]
    public partial bool RootMotion { get; set; }

    public bool HasWearers => Wearers.Count > 0;

    /// <summary>Finishes when the latest assembly has been put together (or failed).</summary>
    public Task Assembling { get; private set; } = Task.CompletedTask;

    /// <summary>Finishes when the characters that wear the shown part have been listed.</summary>
    public Task FindingWearers { get; private set; } = Task.CompletedTask;

    partial void OnRootMotionChanged(bool value) => Player.RootMotion = value;

    partial void OnShowingCharacterChanged(bool value) => OnPropertyChanged(nameof(HasContent));

    partial void OnWearersChanged(IReadOnlyList<WearerRow> value)
    {
        OnPropertyChanged(nameof(HasWearers));
        ApplyWearerFilter();
    }

    partial void OnWearerFilterChanged(string value) => ApplyWearerFilter();

    private void ApplyWearerFilter()
    {
        string[] words = WearerFilter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        VisibleWearers = words.Length == 0
            ? Wearers
            : [.. Wearers.Where(w => words.All(word => word.StartsWith('-')
                ? word.Length == 1 || !w.ToString().Contains(word[1..], StringComparison.OrdinalIgnoreCase)
                : w.ToString().Contains(word, StringComparison.OrdinalIgnoreCase)))];
    }

    partial void OnSelectedWearerChanged(WearerRow? value)
    {
        if (_quiet || value is null)
        {
            return;
        }

        Assembling = OpenCharacterAsync(value.Character, look: null);
    }

    partial void OnSelectedLookChanged(LookRow? value)
    {
        if (_quiet || value is null || _wardrobe is null || _catalogue is null)
        {
            return;
        }

        Assembling = ChangeLookAsync(_catalogue, _wardrobe, value.Outfit);
    }

    partial void OnSelectedDetailChanged(PartDetail value)
    {
        if (!_quiet && ShowingCharacter)
        {
            Assembling = AssembleCharacterAsync();
        }
    }

    partial void OnSelectedVehicleDetailChanged(PartDetail value)
    {
        if (!_quiet && IsVehicle && _vehicleName is { } name && _library is { } library)
        {
            Assembling = LoadVehicleAsync(library, VehicleRig.AtDetail(name, value));
        }
    }

    partial void OnShowWheelsChanged(bool value) => ReassembleVehicle();

    partial void OnSelectedRimChanged(string? value) => ReassembleVehicle();

    partial void OnSelectedTyreChanged(string? value) => ReassembleVehicle();

    partial void OnDoorOpeningChanged(double value) => ApplyDoors();

    private void ReassembleVehicle()
    {
        if (!_quiet && IsVehicle && _vehicleBody is { } body)
        {
            Assembling = AssembleVehicleAsync(body);
        }
    }

    /// <summary>Shows the part on its own again, as decoded.</summary>
    [RelayCommand]
    private void ShowPartOnly()
    {
        _assemblyVersion++;
        ShowingCharacter = false;
        _assembled = null;
        Decoding = DecodeAsync();
    }

    /// <summary>A new resource is shown: what was put together belongs to the old one.</summary>
    private void LeaveAssembly()
    {
        _assemblyVersion++;
        _slotsVersion++;
        ShowingGroom = false;
        _assembled = null;
        _vehicleBody = null;
        _vehicleName = null;
        _hinges = [];
        Player.Editor = null;
        ShowingCharacter = false;
        IsVehicle = false;
        VehicleCaption = string.Empty;
    }

    /// <summary>A model was shown: if it is not one put together here, see what it belongs to.</summary>
    private void OnModelChangedForAssembly(Model? model)
    {
        if (model is null || ReferenceEquals(model, _assembled) || ShowingDictionary || ShowingPhysics)
        {
            return;
        }

        if (ShowingGroom)
        {
            PartsCaption = "A groom on its own: strands of hair or fur, drawn at rest.";
            return;
        }

        _assemblyVersion++;
        _assembled = null;
        ShowingCharacter = false;
        if (Library() is not { } library)
        {
            PartsCaption = "Parts are put together from models in an archive.";
            return;
        }

        if (model.Skeleton is { } skeleton && VehicleRig.IsVehicle(skeleton))
        {
            IsVehicle = true;
            string name = DrawableInfo.Shorten(model.Name);
            _vehicleName = VehicleRig.BaseName(name);
            _quiet = true;
            SelectedVehicleDetail = VehicleRig.DetailOf(name);
            _quiet = false;
            PartsCaption = $"{_vehicleName}: a vehicle. Its wheels come from the game's shared rims and tyres, placed on its {VehicleRig.WheelBones(skeleton).Count} wheel bones.";
            Assembling = AssembleVehicleAsync(model);
            return;
        }

        IsVehicle = false;
        Player.Editor = null;
        _vehicleBody = null;
        string part = DrawableInfo.Shorten(model.Name);
        if (!LooksLikeCharacterPart(part))
        {
            Wearers = [];
            PartsCaption = "This model is not a character's part or a vehicle.";
            return;
        }

        if (_wearersOf != part)
        {
            _wearersOf = part;
            FindingWearers = FindWearersAsync(library, part);
        }
    }

    /// <summary>A person's part names a body code ("_mr1_"); an animal's part starts with its kind ("crm_dog_…_f_00_…").</summary>
    public static bool LooksLikeCharacterPart(string name) =>
        WardrobeCatalogue.CharacterPrefix(name) is not null || name.Split('_').Any(w => WardrobeCatalogue.BodyCode(w) is not null);

    private PartLibrary? Library()
    {
        if (Archive?.Invoke() is not { } archive)
        {
            return null;
        }

        if (_library is not { } known || !ReferenceEquals(known.Index, archive.Index) || !ReferenceEquals(known.Source, archive.Source))
        {
            _library = new PartLibrary(archive.Source, archive.Index, Names, Rules, Textures);
            _catalogue = null;
        }

        return _library;
    }

    private static Task<WardrobeCatalogue> CatalogueOf(PartLibrary library) => WardrobeCatalogue.For(library.Source, library.Index);

    /// <summary>Shows the character whose wardrobe is the entry at <paramref name="entryOffset"/>, put together.</summary>
    public async Task OpenWardrobeAsync(long entryOffset, string caption)
    {
        LeavePhysics();
        LeaveAssembly();
        _resource = null;
        _version++;
        ShowingDictionary = false;
        Caption = caption;
        Drawables = [];
        OnPropertyChanged(nameof(HasDrawables));
        SelectedDrawable = null;
        _wearersOf = null;
        Wearers = [];
        if (Library() is not { } library)
        {
            return;
        }

        ModelCaption = "Reading the archive's characters…";
        WardrobeCatalogue catalogue = _catalogue = await CatalogueOf(library);
        if (catalogue.CharacterAt(entryOffset) is not { } character)
        {
            ModelCaption = "This metadata is not a character's wardrobe.";
            return;
        }

        await OpenCharacterAsync(character, look: null);
    }

    private async Task FindWearersAsync(PartLibrary library, string part)
    {
        int version = _assemblyVersion;
        PartsCaption = $"Looking for the characters that wear {part}…";
        WardrobeCatalogue catalogue;
        try
        {
            catalogue = await CatalogueOf(library);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            PartsCaption = $"The characters could not be read: {ex.Message}";
            return;
        }

        _catalogue = catalogue;
        WearerRow[] rows = await Task.Run(() => catalogue.Wearing(part).Select(c => new WearerRow(c)).ToArray());
        if (_wearersOf != part)
        {
            return;
        }

        _quiet = true;
        Wearers = rows;
        SelectedWearer = null;
        _quiet = false;
        if (version != _assemblyVersion && ShowingCharacter)
        {
            return;
        }

        PartsCaption = rows.Length == 0
            ? $"No character of this archive's {catalogue.Characters.Count:N0} wears {part}."
            : $"{rows.Length:N0} of the archive's {catalogue.Characters.Count:N0} characters wear {part}. Pick one to see it whole.";
    }

    /// <summary>Shows a character put together, in one of its looks (its fullest if none is given).</summary>
    public async Task OpenCharacterAsync(CharacterInfo character, WardrobeOutfit? look)
    {
        if (Library() is not { } library)
        {
            return;
        }

        WardrobeCatalogue catalogue = _catalogue ??= await CatalogueOf(library);
        _character = character;
        _wardrobe = null;
        PartDetail detail = SelectedDetail;
        PartsCaption = $"Reading {character.Name}'s wardrobe and parts…";

        _slotsVersion++;

        // One pass on a worker: the wardrobe (and the others its outfits name), its looks, the slots
        // of the first and the character put together from them. The model and the rows already
        // there are then shown at once, more rows a few a frame.
        var reading = Task.Run(() =>
        {
            if (catalogue.WardrobeOf(character) is not { } wardrobe)
            {
                return default;
            }

            IReadOnlyList<WardrobeOutfit> looks = catalogue.Looks(wardrobe);
            LookRow[] rows = [.. looks.Select((o, i) => new LookRow(o, $"Look {i + 1} of {looks.Count}: {catalogue.Resolve(wardrobe, o).Count(p => p.DrawableKey != 0)} parts"))];
            WardrobeOutfit? first = rows.FirstOrDefault(l => look is not null && l.Outfit.Id == look.Id)?.Outfit ?? rows.FirstOrDefault()?.Outfit;
            List<SlotPlan> plans = first is null ? [] : PlanSlots(catalogue, wardrobe, first);
            return (Wardrobe: wardrobe, Looks: rows, Slots: plans, Built: first is null ? default : TryBuildPlans(library, character, plans, detail));
        });

        // Meanwhile, a frame after the tab has switched, the character's panels show (their rows
        // hidden until they show this character), so their controls are built while the worker
        // reads rather than after, and not in the same frame as the tab.
        await NextFrame();
        if (ReferenceEquals(_character, character) && !reading.IsCompleted && !ShowingCharacter)
        {
            SlotsReady = false;
            ShowingCharacter = true;
        }

        var opened = await reading;
        if (!ReferenceEquals(_character, character))
        {
            return;
        }

        if (opened.Wardrobe is not { } read)
        {
            ShowingCharacter = false;
            PartsCaption = $"{character.Name}'s wardrobe could not be read.";
            return;
        }

        _wardrobe = read;
        _quiet = true;
        Looks = opened.Looks;
        SelectedLook = Looks.FirstOrDefault(l => look is not null && l.Outfit.Id == look.Id) ?? Looks.FirstOrDefault();
        _quiet = false;
        if (SelectedLook is null)
        {
            ShowingCharacter = false;
            PartsCaption = $"{character.Name}'s wardrobe has no look that names a model.";
            return;
        }

        ApplySlots(catalogue, read, opened.Slots);
        await ShowBuiltAsync(character, opened.Built, detail);
        await AddingSlots;
    }

    /// <summary>Another look: its slots worked out and put together on a worker, then shown.</summary>
    private async Task ChangeLookAsync(WardrobeCatalogue catalogue, Wardrobe wardrobe, WardrobeOutfit look)
    {
        if (_library is not { } library || _character is not { } character)
        {
            return;
        }

        PartDetail detail = SelectedDetail;
        var planned = await Task.Run(() =>
        {
            List<SlotPlan> plans = PlanSlots(catalogue, wardrobe, look);
            return (Slots: plans, Built: TryBuildPlans(library, character, plans, detail));
        });
        if (!ReferenceEquals(_wardrobe, wardrobe) || SelectedLook?.Outfit != look)
        {
            return;
        }

        ApplySlots(catalogue, wardrobe, planned.Slots);
        await ShowBuiltAsync(character, planned.Built, detail);
        await AddingSlots;
    }

    /// <summary>
    /// A slot to show: the part a look puts on, what else the wardrobe has for it, its variants,
    /// the one picked, and the part as worn in it.
    /// </summary>
    private sealed record SlotPlan(WardrobePart Part, IReadOnlyList<SlotOption> Options, IReadOnlyList<VariantOption> Variants, VariantOption? Variant, WardrobePart Worn);

    /// <summary>The slots of a look, each with its options (reads any wardrobe its items are built on).</summary>
    private static List<SlotPlan> PlanSlots(WardrobeCatalogue catalogue, Wardrobe wardrobe, WardrobeOutfit look)
    {
        var plans = new List<SlotPlan>();
        var alternatives = new Dictionary<uint, IReadOnlyList<WardrobePart>>();
        foreach (WardrobePart part in catalogue.Resolve(wardrobe, look))
        {
            if (part.DrawableKey == 0)
            {
                continue;
            }

            if (!alternatives.TryGetValue(part.Category, out IReadOnlyList<WardrobePart>? others))
            {
                alternatives[part.Category] = others = catalogue.Alternatives(wardrobe, part.Category);
            }

            var options = new List<SlotOption> { new(part, PartText(part)) };
            foreach (WardrobePart other in others)
            {
                if (other.Item != part.Item && !(other.DrawableKey == part.DrawableKey && other.Colour == part.Colour))
                {
                    options.Add(new SlotOption(other, PartText(other)));
                }
            }

            IReadOnlyList<VariantOption> variants = VariantsOf(catalogue, wardrobe, part.Item);
            VariantOption? variant = variants.FirstOrDefault(v => v.Variant == part.Variant) ?? variants.FirstOrDefault();
            WardrobePart worn = catalogue.Wear(part.Item, variant?.Variant ?? Wardrobe.Base, wardrobe) ?? part;
            plans.Add(new SlotPlan(part, options, variants, variant, worn));
        }

        return plans;
    }

    /// <summary>
    /// Shows the planned slots: the rows already there are loaded again at once, and any more are
    /// added a few a frame after this (see <see cref="AddingSlots"/>), so the model shows first and
    /// building their controls never holds the window up for long.
    /// </summary>
    private void ApplySlots(WardrobeCatalogue catalogue, Wardrobe wardrobe, IReadOnlyList<SlotPlan> plans)
    {
        int version = ++_slotsVersion;
        _slotNotes = [];
        while (Slots.Count > plans.Count)
        {
            Slots[^1].Changed -= OnSlotChanged;
            Slots.RemoveAt(Slots.Count - 1);
        }

        WardrobePart? Wear(uint item, uint variant) => catalogue.Wear(item, variant, wardrobe);
        IReadOnlyList<VariantOption> Variants(uint item) => VariantsOf(catalogue, wardrobe, item);
        for (int i = 0; i < Slots.Count; i++)
        {
            SlotPlan plan = plans[i];
            Slots[i].Load(SlotName(plan.Part), plan.Options, plan.Options[0], plan.Variants, plan.Variant, Wear, Variants);
        }

        SlotsReady = true;
        ShowingCharacter = true;
        AddingSlots = Slots.Count < plans.Count ? AddSlotsAsync(plans, Slots.Count, Wear, Variants, version) : Task.CompletedTask;
    }

    /// <summary>Adds the rows from <paramref name="from"/> on, a few a frame, unless the slots are shown anew meanwhile.</summary>
    private async Task AddSlotsAsync(IReadOnlyList<SlotPlan> plans, int from, Func<uint, uint, WardrobePart?> wear, Func<uint, IReadOnlyList<VariantOption>> variants, int version)
    {
        for (int i = from; i < plans.Count; i++)
        {
            if ((i - from) % SlotRowsPerFrame == 0)
            {
                await NextFrame();
                if (version != _slotsVersion)
                {
                    return;
                }
            }

            SlotPlan plan = plans[i];
            var row = new SlotRowViewModel(SlotName(plan.Part), plan.Options, plan.Options[0], plan.Variants, plan.Variant, wear, variants)
            {
                Note = (i < _slotNotes.Length ? _slotNotes[i] : null) ?? string.Empty,
            };
            row.Changed += OnSlotChanged;
            Slots.Add(row);
        }
    }

    /// <summary>
    /// On the window's thread, after the window has laid out and drawn what changed so far; at
    /// once elsewhere (tests drive the view model without a window).
    /// </summary>
    private static Task NextFrame() => Dispatcher.UIThread.CheckAccess()
        ? Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background).GetTask()
        : Task.CompletedTask;

    private static string PartText(WardrobePart part) => part.Drawable ?? part.DrawableText;

    /// <summary>
    /// What to call a slot: its category's name where the hash is known, otherwise what its part
    /// says it is ("necklacemulti" in "necklacemulti_mr1_000_…", "collar" in "crm_dog_…_f_00_collar_03").
    /// </summary>
    public static string SlotName(WardrobePart part)
    {
        string known = WardrobeCatalogue.CategoryName(part.Category);
        if (!known.StartsWith("0x", StringComparison.Ordinal) || part.Drawable is not { } name)
        {
            return known;
        }

        string[] words = name.Split('_');
        int start = WardrobeCatalogue.CharacterPrefix(name) is { } prefix ? prefix.Split('_').Length : 0;
        return start < words.Length && words[start].Length > 1 && !words[start].All(char.IsAsciiDigit) ? words[start] : known;
    }

    private static IReadOnlyList<VariantOption> VariantsOf(WardrobeCatalogue catalogue, Wardrobe wardrobe, uint item)
    {
        IReadOnlyList<uint> variants = catalogue.Variants(item, wardrobe);
        string? baseName = catalogue.Wear(item, Wardrobe.Base, wardrobe)?.Drawable;
        return [.. variants.Select(v => new VariantOption(v, VariantText(v, catalogue.Wear(item, v, wardrobe)?.Drawable, baseName)))];
    }

    /// <summary>BASE, LEFT, RIGHT; for a variant with its own model, how its name differs from the base one ("tu_roll").</summary>
    private static string VariantText(uint variant, string? drawable, string? baseName)
    {
        string known = WardrobeCatalogue.VariantName(variant);
        if (!known.StartsWith("0x", StringComparison.Ordinal) || drawable is null || baseName is null || drawable == baseName)
        {
            return known;
        }

        string[] mine = drawable.Split('_'), theirs = baseName.Split('_');
        int same = 0;
        while (same < Math.Min(mine.Length, theirs.Length) && mine[same] == theirs[same])
        {
            same++;
        }

        return same < mine.Length ? string.Join('_', mine[same..]) : known;
    }

    private void OnSlotChanged()
    {
        // Not while the next character is read: its rows are not loaded yet.
        if (!_quiet && ShowingCharacter && _wardrobe is not null)
        {
            Assembling = AssembleCharacterAsync();
        }
    }

    /// <summary>Puts the character together from its shown slots, in the background.</summary>
    private async Task AssembleCharacterAsync()
    {
        if (_library is not { } library || _character is not { } character)
        {
            return;
        }

        int version = ++_assemblyVersion;
        PartDetail detail = SelectedDetail;
        await AddingSlots; // every row, so every slot is put on
        if (version != _assemblyVersion)
        {
            return;
        }

        var worn = Slots.Select(s => (Slot: s, s.IsShown)).ToList();
        PartsCaption = $"Putting {character.Name} together from {worn.Count(w => w.IsShown)} parts…";

        // What each slot wears is worked out on the worker too: it may read a wardrobe.
        Built built = await Task.Run(() => TryBuild(library, character, [.. worn.Select(w => w.IsShown ? w.Slot.Worn : null)], detail));
        await ShowAsync(character, built, version);
    }

    /// <summary>What putting a character together gave, or why it could not be.</summary>
    private readonly record struct Built(CharacterBuild? Build, string? Error);

    private static Built TryBuild(PartLibrary library, CharacterInfo character, IReadOnlyList<WardrobePart?> parts, PartDetail detail)
    {
        try
        {
            return new Built(BuildCharacter(library, character, parts, detail), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return new Built(null, ex.Message);
        }
    }

    /// <summary>The character in the planned slots, each worn as planned (all shown).</summary>
    private static Built TryBuildPlans(PartLibrary library, CharacterInfo character, IReadOnlyList<SlotPlan> plans, PartDetail detail) =>
        TryBuild(library, character, [.. plans.Select(p => (WardrobePart?)p.Worn)], detail);

    /// <summary>Shows what was put together along with the slots just shown; put together again if the detail changed meanwhile.</summary>
    private Task ShowBuiltAsync(CharacterInfo character, Built built, PartDetail detail) =>
        SelectedDetail == detail ? ShowAsync(character, built, ++_assemblyVersion) : AssembleCharacterAsync();

    /// <summary>Shows a character put together, unless something newer was asked for meanwhile.</summary>
    private async Task ShowAsync(CharacterInfo character, Built built, int version)
    {
        if (version != _assemblyVersion)
        {
            return;
        }

        if (built.Build is not { } build)
        {
            PartsCaption = $"{character.Name} could not be put together: {built.Error}";
            return;
        }

        _slotNotes = build.Notes;
        for (int i = 0; i < Slots.Count; i++)
        {
            Slots[i].Note = (i < build.Notes.Length ? build.Notes[i] : null) ?? string.Empty;
        }

        _assembled = build.Model;
        _drivenBones = build.Model.Skeleton is { } skeleton && build.BodyBones > 0 ? Tuple.Create(skeleton, build.BodyBones) : null;
        Model = build.Model;
        ModelCaption = $"{character.Name}, put together: {build.Model.Meshes.Count:N0} meshes, {build.Model.VertexCount:N0} vertices, {build.Model.TriangleCount:N0} triangles. {string.Join(" ", build.Model.Notes)}";
        Details = BuildDetails(build.Model);
        PartsCaption = $"{character.Name} ({character.Kind}): {build.Shown} parts on {build.SkeletonSource}." + (build.Left.Count == 0 ? string.Empty : " " + string.Join(" ", build.Left));

        // Textures in pools not indexed yet: index them, then put the character together again.
        if (await IndexTexturesAsync(build.Model, version))
        {
            await AssembleCharacterAsync();
        }
    }

    /// <summary>
    /// Indexes the texture sources still pending when a model put together here misses textures;
    /// returns true if it did (the parts are then read again, so they find them).
    /// </summary>
    private async Task<bool> IndexTexturesAsync(Model model, int version)
    {
        bool missing = model.Materials.Any(m => (m.Diffuse is not null && !m.HasDiffuse) || (m.Normal is not null && !m.HasNormal));
        if (!missing || Textures is not { HasPending: true } textures || _library is null)
        {
            return false;
        }

        string caption = ModelCaption;
        ModelCaption = $"{caption} Looking for textures in other files…";
        await textures.BuildPendingAsync();
        if (version != _assemblyVersion)
        {
            return false;
        }

        ModelCaption = caption;
        _library = new PartLibrary(_library.Source, _library.Index, Names, Rules, Textures);
        return true;
    }

    /// <summary>What putting a character together gave: the model, a note per slot, and what was left out.</summary>
    private sealed record CharacterBuild(Model Model, string?[] Notes, int Shown, string SkeletonSource, IReadOnlyList<string> Left, int BodyBones);

    /// <summary>Reads the parts (on several threads), dresses them, and joins them on the body's skeleton.</summary>
    private static CharacterBuild BuildCharacter(PartLibrary library, CharacterInfo character, IReadOnlyList<WardrobePart?> parts, PartDetail detail)
    {
        var models = new Model?[parts.Count];
        var notes = new string?[parts.Count];
        Parallel.For(0, parts.Count, i =>
        {
            if (parts[i] is not { } part)
            {
                return;
            }

            if (part.Drawable is not { } name)
            {
                notes[i] = $"No model in this archive is {part.DrawableText}.";
                return;
            }

            try
            {
                Model model = library.Load(name, detail);
                models[i] = ModelAssembly.Dress(model, library.Texture(part.Colour), library.Texture(part.Normal), part.Tint, library.Rules);
            }
            catch (InvalidDataException ex)
            {
                notes[i] = ex.Message;
            }
        });

        // The body's skeleton: the one its body code names ("mr1": ambient_malebody), or an animal's own.
        string? bodyName = BodySkeleton(character);
        Skeleton? body = bodyName is null ? null : library.Skeleton(bodyName);
        var loaded = models.OfType<Model>().ToList();
        string source = bodyName is not null && body is not null ? $"{bodyName} ({body.Count:N0} bones)" : "the parts' own skeletons";
        if (body is null)
        {
            // No body of that name: the first part's own skeleton, merged with the others'.
            body = loaded.Select(m => m.Skeleton).FirstOrDefault(s => s is not null);
        }

        Skeleton? skeleton = body is null ? null : ModelAssembly.Merge(body, loaded);
        int grooms = 0, attached = 0;
        var kept = new List<AssemblyPart>();
        for (int i = 0; i < models.Length; i++)
        {
            if (models[i] is not { } model || parts[i] is not { } part)
            {
                continue;
            }

            if (model.VertexCount <= 3 && model.TriangleCount <= 1)
            {
                // Hair, beards, brows, lashes and fur are strand grooms; their drawable is a stand-in
                // triangle. Which grooms are the part's only the archive's encrypted index says.
                notes[i] = "Strand hair or fur (a groom): Angel9 draws grooms on their own, but which ones are this part's only the archive's encrypted index says. Not drawn.";
                models[i] = null;
                grooms++;
                continue;
            }

            if (skeleton is not null && ModelAssembly.HangsOnWatchBones(model, skeleton))
            {
                notes[i] = "A watch: it hangs on bones the body keeps at its feet, which the game moves to a wrist at run time. Not drawn.";
                models[i] = null;
                attached++;
                continue;
            }

            kept.Add(new AssemblyPart(part.Drawable ?? part.DrawableText, model));
        }

        var left = new List<string>();
        if (grooms > 0)
        {
            left.Add($"{grooms} parts are strand hair or fur (grooms), not drawn: which grooms they use is not known.");
        }

        if (attached > 0)
        {
            left.Add(attached == 1 ? "A watch is left out: the game moves it onto a wrist at run time." : $"{attached} watches are left out: the game moves them onto a wrist at run time.");
        }

        int missing = notes.Count(n => n is not null) - grooms - attached;
        if (missing > 0)
        {
            left.Add($"{missing} parts could not be read; their slots say why.");
        }

        var modelNotes = new List<string> { $"Put together from {kept.Count} parts of {character.Name}'s wardrobe on {source}." };
        modelNotes.AddRange(left);
        if (kept.Any(p => p.Model.Materials.Any(m => m.Color is not null)))
        {
            modelNotes.Add("Clothes are drawn in the tint their wardrobe gives, or plain: their colours come from layered materials Angel9 does not decode.");
        }

        return new CharacterBuild(ModelAssembly.Combine(character.Name, kept, skeleton, modelNotes), notes, kept.Count, source, left, body?.Count ?? 0);
    }

    /// <summary>The fragment holding the skeleton a character's parts are skinned to.</summary>
    public static string? BodySkeleton(CharacterInfo character) => character.Body switch
    {
        null => character.Named ? character.Name : null,
        { } code => (code[0] == 'm', code[1]) switch
        {
            (true, 'r') => "ambient_malebody",
            (false, 'r') => "ambient_femalebody",
            (true, 'b') => "ambient_malebb",
            (false, 'b') => "ambient_femalebb",
            (true, 'o') => "ambient_malexxl",
            (false, 'o') => "ambient_femalexxl",
            (_, 'k' or 'c') => "ambient_kidbody",
            (_, 'i') => "ambient_infantbody",
            _ => null,
        },
    };

    private async Task LoadVehicleAsync(PartLibrary library, string name)
    {
        int version = ++_assemblyVersion;
        VehicleCaption = $"Reading {name}…";
        try
        {
            Model body = await Task.Run(() => library.Load(name, PartDetail.High));
            if (version == _assemblyVersion)
            {
                await AssembleVehicleAsync(body);
            }
        }
        catch (InvalidDataException ex)
        {
            if (version == _assemblyVersion)
            {
                VehicleCaption = $"{name}: {ex.Message}";
            }
        }
    }

    /// <summary>The vehicle with its wheels (from the rim and tyre chosen), in the background.</summary>
    private async Task AssembleVehicleAsync(Model body)
    {
        if (_library is not { } library || body.Skeleton is not { } skeleton)
        {
            return;
        }

        int version = ++_assemblyVersion;
        _vehicleBody = body;
        string name = _vehicleName ?? DrawableInfo.Shorten(body.Name);
        PartDetail detail = SelectedVehicleDetail;
        if (Rims.Count == 0)
        {
            (string[] rims, string[] tyres) = await Task.Run(() => (WheelNames(library, "rim_"), WheelNames(library, "tyre_")));
            _quiet = true;
            Rims = rims;
            Tyres = tyres;
            _quiet = false;
        }

        bool wheels = ShowWheels;
        string? rim = SelectedRim, tyre = SelectedTyre;
        (Model model, string caption, string? defaultRim, string? defaultTyre) built;
        try
        {
            built = await Task.Run(() => BuildVehicle(library, name, body, skeleton, detail, wheels, rim, tyre, Rims, Tyres));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            if (version == _assemblyVersion)
            {
                VehicleCaption = $"The wheels could not be put on: {ex.Message}";
            }

            return;
        }

        if (version != _assemblyVersion)
        {
            return;
        }

        _quiet = true;
        SelectedRim ??= built.defaultRim;
        SelectedTyre ??= built.defaultTyre;
        _quiet = false;
        _assembled = built.model;
        _hinges = VehicleRig.Hinges(built.model);
        Model = built.model;
        VehicleCaption = built.caption + (_hinges.Count == 0 ? " Nothing opens." : $" {_hinges.Count} parts open: {string.Join(", ", _hinges.Select(h => h.Name))}.");
        ApplyDoors();
        if (await IndexTexturesAsync(built.model, version) && _vehicleBody is { } shown)
        {
            await AssembleVehicleAsync(shown);
        }
    }

    private static (Model, string, string?, string?) BuildVehicle(PartLibrary library, string name, Model body, Skeleton skeleton, PartDetail detail, bool wheels,
        string? rim, string? tyre, IReadOnlyList<string> rims, IReadOnlyList<string> tyres)
    {
        Model? shell = library.Has(name) ? TryLoad(library, name, PartDetail.Low) : null;
        IReadOnlyList<WheelSlot> slots = VehicleRig.Wheels(skeleton, shell);
        (string guessRim, string guessTyre) = VehicleRig.DefaultWheels(name, slots);
        string? defaultRim = rims.FirstOrDefault(r => r.Equals(guessRim, StringComparison.OrdinalIgnoreCase)) ?? rims.FirstOrDefault();
        string? defaultTyre = tyres.FirstOrDefault(t => t.Equals(guessTyre, StringComparison.OrdinalIgnoreCase)) ?? tyres.FirstOrDefault();
        rim ??= defaultRim;
        tyre ??= defaultTyre;
        var parts = new List<AssemblyPart> { new(DrawableInfo.Shorten(body.Name), body) };
        string caption;
        if (!wheels || slots.Count == 0)
        {
            caption = slots.Count == 0 ? $"{name} has no wheel bones." : "Wheels are hidden.";
        }
        else if (rim is null || tyre is null)
        {
            caption = "This archive has no rims and tyres (they are in levels.rpf).";
        }
        else
        {
            Model? rimModel = TryLoad(library, VehicleRig.AtDetail(rim, detail), PartDetail.High) ?? TryLoad(library, rim, PartDetail.High);
            Model? tyreModel = TryLoad(library, VehicleRig.AtDetail(tyre, detail), PartDetail.High) ?? TryLoad(library, tyre, PartDetail.High);
            float modelRadius = tyreModel is not null ? VehicleRig.ModelRadius(tyreModel) : rimModel is not null ? VehicleRig.ModelRadius(rimModel) : 0.5f;
            foreach (WheelSlot slot in slots)
            {
                Matrix4x4 placement = VehicleRig.Placement(skeleton, slot, modelRadius);
                uint bone = skeleton.Bones[slot.Bone].Hash;
                if (rimModel is not null)
                {
                    parts.Add(new AssemblyPart($"{slot.Name} rim", ModelAssembly.Attach(rimModel, placement, bone)));
                }

                if (tyreModel is not null)
                {
                    parts.Add(new AssemblyPart($"{slot.Name} tyre", ModelAssembly.Attach(tyreModel, placement, bone)));
                }
            }

            float radius = slots.Average(s => s.Radius);
            caption = $"{slots.Count} wheels ({rim}, {tyre}), {radius * 2:0.00} m across"
                + (shell is null ? ", a guessed size." : $", sized from {name}.")
                + " Which rim the game fits is in data Angel9 does not decode, so pick one.";
        }

        var notes = new List<string>(body.Notes) { caption };
        return (ModelAssembly.Combine(body.Name, parts, skeleton, notes), caption, defaultRim, defaultTyre);
    }

    /// <summary>The wheel library's rims or tyres, by their base names.</summary>
    private static string[] WheelNames(PartLibrary library, string prefix) =>
        [.. library.Labels(prefix).Select(VehicleRig.BaseName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    private static Model? TryLoad(PartLibrary library, string name, PartDetail detail)
    {
        try
        {
            return library.Has(name) ? library.Load(name, detail) : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Opens the doors, bonnet and boot as far as the slider says, through the player's pose editor.</summary>
    private void ApplyDoors()
    {
        if (!IsVehicle || _assembled?.Skeleton is not { } skeleton || _hinges.Count == 0 || DoorOpening <= 0)
        {
            Player.Editor = null;
            return;
        }

        IReadOnlyList<Hinge> hinges = _hinges;
        float amount = (float)(DoorOpening / 100);
        Player.Editor = (posed, pose) =>
        {
            if (ReferenceEquals(posed, skeleton))
            {
                VehicleRig.Open(hinges, amount, pose);
            }
        };
    }
}
