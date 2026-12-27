
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.GameData.Machines;
using SObject = StardewValley.Object;

namespace HeavyBatchFurnace;

public sealed class ModEntry : Mod
{
    private const string GmcmUniqueId = "spacechase0.GenericModConfigMenu";
    private const string HeavyFurnaceId = "(BC)HeavyFurnace";
    private const string HeavyFurnaceAlternateId = "HeavyFurnace";
    private const string CoalId = "382";
    private const int OrePerBar = 5;

    private const string DynamicOutputMethod =
        "HeavyBatchFurnace.ModEntry, HeavyBatchFurnace: GetHeavyBatchOutput";

    private static readonly HashSet<string> MetalOreIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "378",
        "380",
        "384",
        "386",
        "909"
    };

    private ModConfig Config = null!;

    public override void Entry(IModHelper helper)
    {
        Config = helper.ReadConfig<ModConfig>();

        helper.Events.Content.AssetRequested += OnAssetRequested;
        helper.Events.GameLoop.GameLaunched += OnGameLaunched;

        var harmony = new Harmony(ModManifest.UniqueID);
        var method = AccessTools.Method(
            typeof(SObject),
            nameof(SObject.PlaceInMachine)
        );

        if (method is null)
        {
            Monitor.Log(
                "Object.PlaceInMachine tidak ditemukan. Batch dinamis tidak aktif.",
                LogLevel.Error
            );
            return;
        }

        harmony.Patch(
            method,
            prefix: new HarmonyMethod(
                typeof(ModEntry),
                nameof(PlaceInMachinePrefix)
            ),
            finalizer: new HarmonyMethod(
                typeof(ModEntry),
                nameof(PlaceInMachineFinalizer)
            )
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
            setValue: value => Config.ProcessingTimeMultiplier = Math.Round(value, 2),
            name: () => "Heavy Furnace: Pengali Waktu",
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
            name: () => "Heavy Furnace: Menit Minimum",
            tooltip: () => "Durasi minimum proses Heavy Furnace.",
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

            if (machines.TryGetValue(HeavyFurnaceId, out MachineData? heavyFurnace) ||
                machines.TryGetValue(HeavyFurnaceAlternateId, out heavyFurnace))
            {
                ApplyHeavyFurnaceSettings(heavyFurnace);
            }
        });
    }

    private void ApplyHeavyFurnaceSettings(MachineData machine)
    {
        // Coal dihapus hanya dari Heavy Furnace.
        RemoveCoalRequirement(machine);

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
            if (rule.MinutesUntilReady > 0)
            {
                int scaled = (int)Math.Round(
                    rule.MinutesUntilReady * multiplier
                );

                rule.MinutesUntilReady = Math.Max(
                    minimumMinutes,
                    scaled
                );
            }

            if (rule.OutputItem is null || !HasMetalOreTrigger(rule))
                continue;

            foreach (MachineItemOutput output in rule.OutputItem)
            {
                output.OutputMethod = DynamicOutputMethod;

                // Jangan timpa stack yang dihitung oleh OutputMethod.
                output.MinStack = -1;
                output.MaxStack = -1;
            }
        }
    }

    // Signature disesuaikan dengan callback output mesin Stardew Valley.
    public static Item GetHeavyBatchOutput(
        SObject machine,
        Item inputItem,
        bool probe,
        MachineItemOutput outputData,
        Farmer player,
        ref int? overrideMinutesUntilReady
    )
    {
        overrideMinutesUntilReady = null;

        if (inputItem is null || outputData?.ItemId is null)
            return null!;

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
        out List<TriggerCountBackup>? __state
    )
    {
        __state = null;

        if (!IsHeavyFurnace(__instance) ||
            machineData?.OutputRules is null ||
            inputItem is null)
        {
            return;
        }

        string inputId = NormalizeObjectId(inputItem.ItemId);

        if (!MetalOreIds.Contains(inputId))
            return;

        // 103 ore = 100 diproses.
        // 6 ore = 5 diproses.
        // 4 ore = tidak memenuhi syarat.
        int acceptedBatch = Math.Max(
            OrePerBar,
            inputItem.Stack / OrePerBar * OrePerBar
        );

        var backups = new List<TriggerCountBackup>();

        foreach (MachineOutputRule rule in machineData.OutputRules)
        {
            if (rule.Triggers is null)
                continue;

            foreach (MachineOutputTriggerRule trigger in rule.Triggers)
            {
                if (trigger is null ||
                    !MetalOreIds.Contains(
                        NormalizeObjectId(trigger.RequiredItemId)
                    ))
                {
                    continue;
                }

                backups.Add(
                    new TriggerCountBackup(
                        trigger,
                        trigger.RequiredCount
                    )
                );

                trigger.RequiredCount = acceptedBatch;
            }
        }

        if (backups.Count > 0)
            __state = backups;
    }

    private static Exception? PlaceInMachineFinalizer(
        List<TriggerCountBackup>? __state,
        Exception? __exception
    )
    {
        if (__state is not null)
        {
            foreach (TriggerCountBackup backup in __state)
            {
                backup.Trigger.RequiredCount = backup.OriginalCount;
            }
        }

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
        object? additionalItems = GetMemberValue(
            machine,
            "AdditionalConsumedItems"
        );

        if (additionalItems is not IList list)
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            object? item = list[i];

            if (item is null)
                continue;

            string? itemId = GetStringMember(item, "ItemId");

            if (NormalizeObjectId(itemId) == CoalId)
                list.RemoveAt(i);
        }
    }

    private static object? GetMemberValue(
        object target,
        string memberName
    )
    {
        Type type = target.GetType();

        PropertyInfo? property = type.GetProperty(
            memberName,
            BindingFlags.Public | BindingFlags.Instance
        );

        if (property is not null)
            return property.GetValue(target);

        FieldInfo? field = type.GetField(
            memberName,
            BindingFlags.Public | BindingFlags.Instance
        );

        return field?.GetValue(target);
    }

    private static string? GetStringMember(
        object target,
        string memberName
    )
    {
        return GetMemberValue(target, memberName) as string;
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

    private sealed record TriggerCountBackup(
        MachineOutputTriggerRule Trigger,
        int OriginalCount
    );
}
