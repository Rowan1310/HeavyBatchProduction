
using System;
using System.Collections.Generic;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.GameData.Machines;
using SObject = StardewValley.Object;

namespace HeavyBatchProduction;

public sealed class ModEntry : Mod
{
    private const string GmcmUniqueId = "spacechase0.GenericModConfigMenu";

    private const string HeavyFurnaceId = "(BC)HeavyFurnace";
    private const string HeavyFurnaceAlternateId = "HeavyFurnace";

    private const string CoalId = "382";
    private const int BatchSize = 5;
    private const int OrePerBar = 5;

    private const string DynamicOutputMethod =
        "HeavyBatchProduction.ModEntry, HeavyBatchProduction: GetHeavyBatchOutput";

    private static readonly HashSet<string> MetalOreIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "378",
        "380",
        "384",
        "386",
        "909"
    };

    // Mesin yang menggunakan sistem batch umum.
    // Recycling Machine dan Slime Egg-Press sengaja belum dimasukkan:
    // keduanya memerlukan sistem antrean hasil acak.
    private static readonly HashSet<string> BatchMachineIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "(BC)13",          // Furnace
        "(BC)24",          // Mayonnaise Machine
        "(BC)16",          // Cheese Press
        "(BC)17",          // Loom
        "(BC)19",          // Oil Maker
        "(BC)12",          // Keg
        "(BC)15",          // Preserves Jar
        "(BC)FishSmoker",  // Fish Smoker
        "(BC)Dehydrator",  // Dehydrator
        "(BC)163"          // Cask
    };

    private ModConfig Config = null!;

    [ThreadStatic]
    private static BatchContext? ActiveBatch;

    public override void Entry(IModHelper helper)
    {
        Config = helper.ReadConfig<ModConfig>();

        helper.Events.Content.AssetRequested += OnAssetRequested;
        helper.Events.GameLoop.GameLaunched += OnGameLaunched;

        Harmony harmony = new Harmony(ModManifest.UniqueID);

        var placeMethod = AccessTools.Method(
            typeof(SObject),
            nameof(SObject.PlaceInMachine)
        );

        if (placeMethod is null)
        {
            Monitor.Log(
                "Object.PlaceInMachine tidak ditemukan. Batch production tidak aktif.",
                LogLevel.Error
            );

            return;
        }

        harmony.Patch(
            placeMethod,
            prefix: new HarmonyMethod(
                typeof(ModEntry),
                nameof(PlaceInMachinePrefix)
            ),
            finalizer: new HarmonyMethod(
                typeof(ModEntry),
                nameof(PlaceInMachineFinalizer)
            )
        );

        var outputMethod = AccessTools.Method(
            typeof(MachineDataUtility),
            nameof(MachineDataUtility.GetOutputItem)
        );

        if (outputMethod is null)
        {
            Monitor.Log(
                "MachineDataUtility.GetOutputItem tidak ditemukan. Pengali output tidak aktif.",
                LogLevel.Error
            );

            return;
        }

        harmony.Patch(
            outputMethod,
            postfix: new HarmonyMethod(
                typeof(ModEntry),
                nameof(GetOutputItemPostfix)
            )
        );

        Monitor.Log(
            "Heavy Batch Production berhasil dimuat.",
            LogLevel.Info
        );
    }

    private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
    {
        var gmcm = Helper.ModRegistry.GetApi<IGenericModConfigMenuApi>(
            GmcmUniqueId
        );

        if (gmcm is null)
            return;

        gmcm.Register(
            mod: ModManifest,
            reset: () => Config = new ModConfig(),
            save: () =>
            {
                Helper.WriteConfig(Config);
                Helper.GameContent.InvalidateCache("Data/Machines");
            }
        );

        gmcm.AddNumberOption(
            mod: ModManifest,
            getValue: () => (float)Config.ProcessingTimeMultiplier,
            setValue: value =>
                Config.ProcessingTimeMultiplier = Math.Round(value, 2),
            name: () => "Pengali Waktu Produksi",
            tooltip: () => "0.5 = setengah waktu normal; 1.0 = waktu normal.",
            min: 0.05f,
            max: 2.0f,
            interval: 0.05f,
            formatValue: value => $"{value:0.00}x"
        );

        gmcm.AddNumberOption(
            mod: ModManifest,
            getValue: () => Config.MinimumProcessingMinutes,
            setValue: value => Config.MinimumProcessingMinutes = value,
            name: () => "Menit Minimum Produksi",
            tooltip: () => "Batas minimum durasi produksi dalam menit game.",
            min: 1,
            max: 240,
            interval: 5
        );
    }

    private void OnAssetRequested(object? sender, AssetRequestedEventArgs e)
    {
        if (!e.NameWithoutLocale.IsEquivalentTo("Data/Machines"))
            return;

        e.Edit(asset =>
        {
            var machines = asset.AsDictionary<string, MachineData>().Data;

            foreach (string machineId in BatchMachineIds)
            {
                if (machines.TryGetValue(machineId, out MachineData? machine))
                    ApplyProcessingTime(machine);
            }

            if (machines.TryGetValue(HeavyFurnaceId, out MachineData? heavyFurnace) ||
                machines.TryGetValue(HeavyFurnaceAlternateId, out heavyFurnace))
            {
                ApplyHeavyFurnaceSettings(heavyFurnace);
            }
        });
    }

    private void ApplyProcessingTime(MachineData machine)
    {
        if (machine.OutputRules is null)
            return;

        double multiplier = Math.Clamp(
            Config.ProcessingTimeMultiplier,
            0.01,
            10.0
        );

        int minimumMinutes = Math.Max(
            1,
            Config.MinimumProcessingMinutes
        );

        foreach (MachineOutputRule rule in machine.OutputRules)
        {
            if (rule.MinutesUntilReady <= 0)
                continue;

            int scaled = (int)Math.Round(
                rule.MinutesUntilReady * multiplier
            );

            rule.MinutesUntilReady = Math.Max(
                minimumMinutes,
                scaled
            );
        }
    }

    private void ApplyHeavyFurnaceSettings(MachineData machine)
    {
        // Heavy Furnace tetap tidak membutuhkan coal.
        RemoveCoalRequirement(machine);

        ApplyProcessingTime(machine);

        if (machine.OutputRules is null)
            return;

        foreach (MachineOutputRule rule in machine.OutputRules)
        {
            if (rule.OutputItem is null || !HasMetalOreTrigger(rule))
                continue;

            foreach (MachineItemOutput output in rule.OutputItem)
            {
                output.OutputMethod = DynamicOutputMethod;
                output.MinStack = -1;
                output.MaxStack = -1;
            }
        }
    }

    // Callback output dinamis untuk Heavy Furnace.
    // Parameter Farmer player diperlukan oleh signature callback mesin.
    public static Item GetHeavyBatchOutput(
        SObject machine,
        Item inputItem,
        bool probe,
        MachineItemOutput outputData,
        Farmer player,
        out int? overrideMinutesUntilReady
    )
    {
        overrideMinutesUntilReady = null;

        if (inputItem is null ||
            outputData?.ItemId is null)
        {
            return null!;
        }

        int bars = inputItem.Stack / OrePerBar;

        if (bars < 1)
            return null!;

        return ItemRegistry.Create(
            outputData.ItemId,
            bars,
            allowNull: true
        )!;
    }

    private static void PlaceInMachinePrefix(
        SObject __instance,
        MachineData machineData,
        Item inputItem,
        Farmer who,
        out PatchState? __state
    )
    {
        __state = null;

        if (machineData?.OutputRules is null || inputItem is null)
            return;

        bool isHeavyFurnace = IsHeavyFurnace(__instance);

        if (isHeavyFurnace)
        {
            if (!MetalOreIds.Contains(NormalizeObjectId(inputItem.ItemId)))
                return;
        }
        else if (!BatchMachineIds.Contains(__instance.QualifiedItemId))
        {
            return;
        }

        GameLocation location = __instance.Location;

        Farmer player = who ?? Game1.MasterPlayer;

        bool foundRule = MachineDataUtility.TryGetMachineOutputRule(
            __instance,
            machineData,
            MachineOutputTrigger.ItemPlacedInMachine,
            inputItem,
            player,
            location,
            out _,
            out MachineOutputTriggerRule? triggerRule,
            out _,
            out MachineOutputTriggerRule? triggerIgnoringCount
        );

        triggerRule ??= triggerIgnoringCount;

        if (triggerRule is null)
            return;

        int originalRequiredCount = Math.Max(
            1,
            triggerRule.RequiredCount
        );

        int batchUnit = LeastCommonMultiple(
            BatchSize,
            originalRequiredCount
        );

        PatchState state = new(ActiveBatch);

        state.TriggerBackup = new TriggerBackup(
            triggerRule,
            triggerRule.RequiredCount
        );

        __state = state;

        // Tidak cukup untuk satu batch:
        // naikkan RequiredCount supaya game menolak input yang kurang.
        if (inputItem.Stack < batchUnit)
        {
            triggerRule.RequiredCount = batchUnit;
            return;
        }

        int acceptedBatch = inputItem.Stack / batchUnit * batchUnit;

        if (acceptedBatch < batchUnit)
        {
            triggerRule.RequiredCount = batchUnit;
            return;
        }

        triggerRule.RequiredCount = acceptedBatch;

        int multiplier = acceptedBatch / originalRequiredCount;

        if (isHeavyFurnace)
        {
            // Heavy Furnace menghitung jumlah bar sendiri:
            // input stack / 5.
            state.OutputMultiplier = 1;
            state.IsHeavyFurnace = true;
            return;
        }

        state.OutputMultiplier = multiplier;
        state.IsHeavyFurnace = false;

        // Bahan tambahan seperti coal ikut dikalikan.
        if (machineData.AdditionalConsumedItems is not null)
        {
            foreach (MachineItemAdditionalConsumedItems additional in
                     machineData.AdditionalConsumedItems)
            {
                state.AdditionalBackups.Add(
                    new AdditionalBackup(
                        additional,
                        additional.RequiredCount
                    )
                );

                additional.RequiredCount = checked(
                    additional.RequiredCount * multiplier
                );
            }
        }

        ActiveBatch = new BatchContext(
            multiplier,
            isHeavyFurnace
        );
    }

    private static void GetOutputItemPostfix(
        ref Item __result,
        MachineItemOutput outputData,
        bool probe
    )
    {
        if (probe ||
            __result is null ||
            ActiveBatch is null ||
            ActiveBatch.IsHeavyFurnace)
        {
            return;
        }

        int multiplier = ActiveBatch.OutputMultiplier;

        if (multiplier <= 1)
            return;

        long scaledStack = (long)__result.Stack * multiplier;

        __result.Stack = (int)Math.Min(
            int.MaxValue,
            scaledStack
        );
    }

    private static Exception? PlaceInMachineFinalizer(
        PatchState? __state,
        Exception? __exception
    )
    {
        if (__state is null)
            return __exception;

        if (__state.TriggerBackup is not null)
        {
            __state.TriggerBackup.Trigger.RequiredCount =
                __state.TriggerBackup.OriginalCount;
        }

        foreach (AdditionalBackup backup in __state.AdditionalBackups)
        {
            backup.Item.RequiredCount = backup.OriginalCount;
        }

        ActiveBatch = __state.PreviousBatch;

        return __exception;
    }

    private static bool HasMetalOreTrigger(MachineOutputRule rule)
    {
        if (rule.Triggers is null)
            return false;

        foreach (MachineOutputTriggerRule trigger in rule.Triggers)
        {
            if (trigger is not null &&
                MetalOreIds.Contains(
                    NormalizeObjectId(trigger.RequiredItemId)
                ))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHeavyFurnace(SObject machine)
    {
        return machine.QualifiedItemId.Equals(
                   HeavyFurnaceId,
                   StringComparison.OrdinalIgnoreCase
               ) ||
               machine.QualifiedItemId.Equals(
                   HeavyFurnaceAlternateId,
                   StringComparison.OrdinalIgnoreCase
               );
    }

    private static void RemoveCoalRequirement(MachineData machine)
    {
        if (machine.AdditionalConsumedItems is null)
            return;

        for (int i = machine.AdditionalConsumedItems.Count - 1; i >= 0; i--)
        {
            MachineItemAdditionalConsumedItems item =
                machine.AdditionalConsumedItems[i];

            if (NormalizeObjectId(item.ItemId) == CoalId)
                machine.AdditionalConsumedItems.RemoveAt(i);
        }
    }

    private static int LeastCommonMultiple(int a, int b)
    {
        return checked(a / GreatestCommonDivisor(a, b) * b);
    }

    private static int GreatestCommonDivisor(int a, int b)
    {
        while (b != 0)
        {
            int remainder = a % b;
            a = b;
            b = remainder;
        }

        return Math.Abs(a);
    }

    private static string NormalizeObjectId(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return string.Empty;

        itemId = itemId.Trim();

        if (itemId.StartsWith(
            "(O)",
            StringComparison.OrdinalIgnoreCase
        ))
        {
            return itemId[3..];
        }

        return itemId;
    }

    private sealed class PatchState
    {
        public BatchContext? PreviousBatch { get; }

        public TriggerBackup? TriggerBackup { get; set; }

        public List<AdditionalBackup> AdditionalBackups { get; } = new();

        public int OutputMultiplier { get; set; } = 1;

        public bool IsHeavyFurnace { get; set; }

        public PatchState(BatchContext? previousBatch)
        {
            PreviousBatch = previousBatch;
        }
    }

    private sealed record BatchContext(
        int OutputMultiplier,
        bool IsHeavyFurnace
    );

    private sealed record TriggerBackup(
        MachineOutputTriggerRule Trigger,
        int OriginalCount
    );

    private sealed record AdditionalBackup(
        MachineItemAdditionalConsumedItems Item,
        int OriginalCount
    );
}
