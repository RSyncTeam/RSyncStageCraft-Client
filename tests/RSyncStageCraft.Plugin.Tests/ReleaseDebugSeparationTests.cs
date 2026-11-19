#nullable enable
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Release holds no user-reachable development tooling. No build holds a
/// Debug Tools window, self-test controller, registration or spike UI. The
/// owner's Debug appearance controls exist only with a dev-plugin runner. A
/// Debug build (RSC_DEVELOPMENT) loaded as a dev plugin differs from a Release
/// build also exposes the guarded human appearance buttons, actor diagnostics, and capturing
/// skeleton groups for preview (never uploaded), and in T3-1's one invocation
/// path (R-1): a command used only from the Dalamud log window's console, which
/// composes the human puppet host through its runner and nothing else (R-1b).
/// A Release build has none of that runner, its command, its adapters or its
/// IPC labels (checked as positive absence below).
///
/// Every test runs in both CI jobs, so absence is checked in both builds.
/// </summary>
public sealed class ReleaseDebugSeparationTests
{
#if RSC_DEVELOPMENT
    private const bool Debug = true;
#else
    private const bool Debug = false;
#endif

    private static readonly PluginMetadata Plugin = new(typeof(DevelopmentBuild).Assembly.Location);
    private static readonly PluginMetadata Client = new(typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly.Location);

    [Fact]
    public void TheTestsAndThePluginWereBuiltInTheSameConfiguration()
    {
        Assert.Equal(Debug, DevelopmentBuild.Enabled);
        Assert.Equal(Debug, DevelopmentBuild.ToolsEnabled(isDevPlugin: true));
        Assert.False(DevelopmentBuild.ToolsEnabled(isDevPlugin: false));
    }

    // The five tabs and the Settings sections are the same in both builds;
    // there is no Development section and no way to open Debug Tools.
    [Fact]
    public void TheMainWindowNavigationIsTheSameInBothBuilds()
    {
        Assert.Equal<(string, MainTab)>(
            [
                ("Scene here", MainTab.SceneHere),
                ("Furniture & lights", MainTab.FurnitureAndLights),
                ("Actors", MainTab.Actors),
                ("Appearances", MainTab.Appearances),
                ("Settings", MainTab.Settings),
            ],
            PluginNavigation.Tabs);
        Assert.Equal(5, Enum.GetNames<MainTab>().Length);

        Assert.Equal<(string, SettingsSection)>(
            [
                ("Server", SettingsSection.Server),
                ("Plugins", SettingsSection.Plugins),
                ("Location details", SettingsSection.LocationDetails),
                ("About", SettingsSection.About),
            ],
            PluginNavigation.SettingsSections);
        Assert.DoesNotContain("Development", Enum.GetNames<SettingsSection>());
        Assert.False(Plugin.HasType("RSyncStageCraft.Ui.PluginWindowKind"));
    }

    [Fact]
    public void NoBuildHasADebugToolsWindow()
    {
        Assert.DoesNotContain(Plugin.TypeNames, name => name.EndsWith("PluginTestSettingsWindow", StringComparison.Ordinal));
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.PluginUi", "OpenSettings"));
        Assert.False(Plugin.HasField("RSyncStageCraft.Ui.PluginUi", "settingsWindow"));
        Assert.True(Plugin.HasType("RSyncStageCraft.Ui.PluginUi+PluginMainWindow"));
        Assert.False(Plugin.HasField("RSyncStageCraft.Ui.PluginUi+PluginMainWindow", "openDebugTools"));
    }

    [Fact]
    public void NoSelfTestControllerOrSelfTestExists()
    {
        Assert.DoesNotContain(Plugin.TypeNames, name => name.Contains("SelfTest", StringComparison.Ordinal));
        Assert.Empty(Plugin.Callers(target =>
            target.Type.Contains("SelfTest", StringComparison.Ordinal) ||
            target.Name.Contains("SelfTest", StringComparison.Ordinal)));
    }

    [Fact]
    public void NoSpikeTypeMemberOrCallExists()
    {
        Assert.DoesNotContain(Plugin.TypeNames, name => name.Contains("Spike", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Plugin.Callers(target =>
            target.Type.Contains("Spike", StringComparison.OrdinalIgnoreCase) ||
            target.Name.Contains("Spike", StringComparison.OrdinalIgnoreCase)));
        foreach (var field in new[] { "spikeArmed", "replaceArmed", "spikeTimelineId", "spikeTimelineSearch", "spikeTimelineResults" })
            Assert.False(Plugin.HasField("RSyncStageCraft.Ui.ActorWindow", field));
    }

    [Fact]
    public void OnlyTheProductionCompositionSwitchesDevelopmentDiagnostics()
    {
        // Nothing outside Core sets the host's development switch; the plugin
        // passes it once, through DevelopmentBuild, at composition.
        Assert.Empty(Plugin.Callers(target =>
                target.Type == "RSyncStageCraft.Core.Actors.ActorLocalObjectHost" && target.Name == "set_DevelopmentToolsEnabled")
            .Where(caller => !caller.Type.StartsWith("RSyncStageCraft.Core.", StringComparison.Ordinal)));
    }

    [Fact]
    public void ThePluginComposesActorsThroughTheDevelopmentSwitch()
    {
        var callers = Plugin.Callers(target => target.Type == "RSyncStageCraft.DevelopmentBuild" && target.Name == "ToolsEnabled");
        Assert.Contains(callers, caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
    }

    [Fact]
    public void OnlyTheProductionCompositionSetsTheCaptureOptions()
    {
        // The capture options turn skeleton groups on. The plugin builds them
        // once, from DevelopmentBuild.ToolsEnabled, and nothing else in the
        // plugin constructs, copies or sets them. Calls into the Client
        // assembly are member references to type references, which Callers
        // does not resolve, so they are read through ReferenceCallers.
        const string options = "RSyncStageCraft.Core.Appearance.AppearanceCaptureOptions";
        var callers = Plugin.ReferenceCallers(target => target.Type == options &&
            target.Name is ".ctor" or "set_AllowSkeletonGroups" or "set_AllowDeformer" or "<Clone>$").ToArray();
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") }, callers);
        Assert.Contains(new MethodName("RSyncStageCraft.PluginConnection", ".ctor"),
            Plugin.ReferenceCallers(target => target.Type == options && target.Name == ".ctor"));
        // The reader's race switch is passed from the same options, in the same place.
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Appearance.GameAppearanceCaptureReader" && target.Name == ".ctor"));
    }

    [Fact]
    public void NothingInThePluginReceivesASkeletonGroup()
    {
        // Receiving a skeleton group through the W1 receiver is not wired: no
        // plugin method constructs, copies, reads or sets the receive options,
        // calls HoldBundleAsync, touches a bundle hold or uses the Debug
        // skeleton-group receiver. (HV-6, Debug only, receives a format-3
        // human package through the appearance cache instead; the next tests.)
        const string options = "RSyncStageCraft.Core.Appearance.AppearanceReceiveOptions";
        const string hold = "RSyncStageCraft.Core.Appearance.AppearanceBundleHold";
        const string client = "RSyncStageCraft.Core.Appearance.AppearanceTransferClient";
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type is options or hold ||
            (target.Type == client && target.Name == "HoldBundleAsync") ||
            SkeletonGroupReceiverTypes.Contains(target.Type)));
        // Nor does the plugin name the receiver's types at all: no field,
        // parameter, local, call or implementation of the host port.
        Assert.Empty(Plugin.ReferencedTypeNames.Intersect(SkeletonGroupReceiverTypes, StringComparer.Ordinal));
    }

    /// <summary>The Debug skeleton-group receiver (W1) and everything only it uses; not wired to any plugin code.</summary>
    private static readonly string[] SkeletonGroupReceiverTypes =
    [
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiver",
        "RSyncStageCraft.Core.Appearance.ISkeletonGroupAssignmentPort",
        "RSyncStageCraft.Core.Appearance.ActorSlotKey",
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiveResult",
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiveStatus",
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiveStep",
    ];

    /// <summary>The stage-3 Debug human puppet host (H-0): Client code under RSC_DEVELOPMENT only.</summary>
    private const string HumanPuppetNamespace = "RSyncStageCraft.Core.Actors.Humans.";

    [Fact]
    public void TheHumanPuppetHostIsCompiledOutOfRelease()
    {
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "HumanPuppetHost") is not null);
        Assert.Equal(Debug, client.GetTypes().Any(type => type.FullName!.StartsWith(HumanPuppetNamespace, StringComparison.Ordinal)));
    }

    private const string HumanPuppetHostType = HumanPuppetNamespace + "HumanPuppetHost";
    private const string T3SequenceType = HumanPuppetNamespace + "HumanPuppetT3Sequence";
    private const string T3RunType = "RSyncStageCraft.HumanPuppetT3Run";

    /// <summary>T3-1's plugin types (A1–A5): Debug only.</summary>
    private static readonly string[] T3PluginTypes =
    [
        T3RunType,
        "RSyncStageCraft.Adapters.HumanPuppetNativeBackend",
        "RSyncStageCraft.Adapters.HumanParentMapIpc",
        "RSyncStageCraft.Adapters.HumanPenumbraReadIpc",
        "RSyncStageCraft.Adapters.HumanGlamourerReadIpc",
        "RSyncStageCraft.Adapters.HumanPuppetT3Probe",
    ];

    [Fact]
    public void OnlyTheT3RunnerComposesTheHumanPuppetHost()
    {
        if (!DebugBuild())
        {
            // Release: no plugin method names, constructs, calls or implements any human puppet type.
            Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith(HumanPuppetNamespace, StringComparison.Ordinal)));
            Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith(HumanPuppetNamespace, StringComparison.Ordinal));
            return;
        }
        // R-1b, Debug: the plugin never constructs the host itself. In the
        // Client only the T3-1 sequence constructs it; in the plugin only the
        // runner constructs the sequence and the adapters; and only the
        // connection's constructor constructs the runner. That the site is
        // inside DevelopmentBuild.ToolsEnabled is not proved here (IL cannot
        // prove a runtime branch, and the constructor calls ToolsEnabled for
        // other tools too): the #if around the site and the branch are the guards.
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == HumanPuppetHostType && target.Name == ".ctor"));
        Assert.Equal(new[] { new MethodName(T3SequenceType, ".ctor") },
            Client.Callers(target => target.Type == HumanPuppetHostType && target.Name == ".ctor").ToArray());
        Assert.Equal(new[] { new MethodName(T3RunType, ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == T3SequenceType && target.Name == ".ctor").ToArray());
        foreach (var adapter in T3PluginTypes.Skip(1))
            Assert.Equal(new[] { new MethodName(T3RunType, ".ctor") },
                Plugin.Callers(target => target.Type == adapter && target.Name == ".ctor").ToArray());
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == T3RunType && target.Name == ".ctor").ToArray());
    }

    [Fact]
    public void NothingCallsTheHumanPuppetAssignment()
    {
        // F1's assignment path stays unreachable in both builds: no Client or
        // plugin method calls it, so A3's throwing write members are never reached.
        Assert.Empty(Client.Callers(target => target.Type == HumanPuppetHostType && target.Name == "AssignTemporaryCollection"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == HumanPuppetHostType && target.Name == "AssignTemporaryCollection"));
    }

    [Fact]
    public void TheKindRestoreExistsOnlyInDebugAndOnlyTheSpawnCallsIt()
    {
        // R-8a: the only kind restore is the human puppet backend's. Release
        // has no restore member, implementation or caller; in Debug only the
        // host's spawn calls it, only the T3-1 native backend implements it,
        // and no plugin method calls it.
        const string backend = HumanPuppetNamespace + "IHumanPuppetBackend";
        const string native = "RSyncStageCraft.Adapters.HumanPuppetNativeBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(backend)?.GetMethod("RestoreKind") is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "HumanPuppetKindPair") is not null);
        Assert.Equal(Debug, Plugin.HasMethod(native, "RestoreKind"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "RestoreKind"));
        if (!DebugBuild())
        {
            Assert.Empty(Client.Callers(target => target.Name == "RestoreKind"));
            return;
        }
        Assert.Equal(new[] { new MethodName(HumanPuppetHostType, "SpawnCore") },
            Client.Callers(target => target.Name == "RestoreKind").ToArray());
    }

    [Theory]
    [InlineData("CreateTemporaryCollection")]
    [InlineData("AssignTemporaryCollection")]
    [InlineData("DeleteTemporaryCollection")]
    [InlineData("AddTemporaryMod")]
    [InlineData("RemoveTemporaryMod")]
    [InlineData("SetCollectionForObject")]
    [InlineData("SetCollection")]
    [InlineData("RedrawObject")]
    [InlineData("RedrawAll")]
    public void NoBuildReferencesAPenumbraWrite(string subscriber)
    {
        if (DebugBuild() && Hv2PenumbraWrites.Contains(subscriber))
        {
            // Debug, HV-2 only: exactly this subscriber (not one whose name
            // merely starts with it, such as a mod for every collection),
            // called only by HV-2's adapter.
            Assert.Equal(new[] { "Penumbra.Api.IpcSubscribers." + subscriber }, Plugin.ReferencedTypeNames
                .Where(name => name.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal)).ToArray());
            var callers = Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(callers);
            Assert.All(callers, caller => Assert.True(InHv2Adapter(caller), caller.ToString()));
            // The same name-based check as Release: any Penumbra member named
            // like the write, on any type, is called from the adapter only.
            var named = Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) &&
                target.Name.StartsWith(subscriber, StringComparison.Ordinal)).ToArray();
            Assert.DoesNotContain(named, caller => !InHv2Adapter(caller));
            Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Penumbra." + subscriber, StringComparison.Ordinal));
            return;
        }
        // Both builds (Release for HV-2's own calls too; the redraws in Debug
        // as well, since HV-2 redraws through the game, not Penumbra): no
        // temporary collection or mod, no collection write and no redraw: no such
        // Penumbra.Api subscriber (or one whose name starts with it), no call
        // to one, and no such IPC label.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name =>
            name.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) &&
            (target.Type.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal) ||
             target.Name.StartsWith(subscriber, StringComparison.Ordinal))));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Penumbra." + subscriber, StringComparison.Ordinal));
    }

    [Fact]
    public void EveryPenumbraSubscriberReferencedIsOnTheReadAllowlist()
    {
        // An allowlist, not only a denylist: any Penumbra.Api subscriber not
        // named here (a write, a redraw, a mod or settings change) fails.
        const string prefix = "Penumbra.Api.IpcSubscribers.";
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "ApiVersion", "GetGameObjectResourcePaths", "GetModDirectory" };
        if (DebugBuild())
        {
            allowed.UnionWith(new[] { "GetCollection", "GetCollectionForObject", "GetCollections", "GetCutsceneParentIndex", "SetCutsceneParentIndex",
                "Initialized", "Disposed" });
            // HV-2's read, and its writes (kept to its adapter by NoBuildReferencesAPenumbraWrite).
            allowed.Add("GetMetaManipulations");
            allowed.UnionWith(Hv2PenumbraWrites);
        }
        var referenced = Plugin.ReferencedTypeNames.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => name[prefix.Length..]).ToArray();
        Assert.NotEmpty(referenced);
        Assert.DoesNotContain(referenced, name => !allowed.Contains(name));
    }

    // A branch on the constant itself is unreachable code (CS0162) in one build.
    private static bool DebugBuild() => Debug;

    [Fact]
    public void TheT3RunnerItsCommandAndItsIpcExistOnlyInDebug()
    {
        // Positive absence in Release (and presence in Debug, so the check is not vacuous).
        foreach (var type in T3PluginTypes)
            Assert.Equal(Debug, Plugin.HasType(type));
        Assert.Equal(Debug, Plugin.TypeNames.Any(name => name.Contains("HumanPuppet", StringComparison.Ordinal)));
        Assert.Equal(Debug, Plugin.ReferencedTypeNames.Any(name => name.StartsWith(HumanPuppetNamespace, StringComparison.Ordinal)));
        foreach (var subscriber in new[] { "SetCutsceneParentIndex", "GetCutsceneParentIndex", "GetCollection", "GetCollectionForObject", "GetCollections" })
            Assert.Equal(Debug, Plugin.ReferencedTypeNames.Contains("Penumbra.Api.IpcSubscribers." + subscriber));
        Assert.Equal(Debug, Plugin.ReferencedTypeNames.Contains("Glamourer.Api.IpcSubscribers.CanUnlock"));
        Assert.Equal(Debug, Plugin.UserStrings.Any(value => value.StartsWith("CustomizePlus.", StringComparison.Ordinal)));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("/rsct31"));
        Assert.Equal(Debug, Plugin.ReferencedTypeNames.Contains("Dalamud.Plugin.Services.ICommandManager"));
        Assert.Equal(Debug, Plugin.ReferencedTypeNames.Contains("Dalamud.Game.Command.CommandInfo"));
    }

    private const string Hv1RunType = "RSyncStageCraft.HumanActorBaselineRun";
    private const string Hv1NativeType = "RSyncStageCraft.Adapters.HumanActorNativeBackend";
    private const string Hv1BaselineType = HumanPuppetNamespace + "HumanActorBaseline";

    [Fact]
    public void TheHv1RunnerItsCommandAndItsAdapterExistOnlyInDebug()
    {
        // HV-1: positive absence in Release, and in Debug one composition
        // site: the connection constructs the runner, and only the runner
        // constructs the native adapter and the baseline.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(Hv1BaselineType) is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "IHumanActorBackend") is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv1RunType));
        Assert.Equal(Debug, Plugin.HasType(Hv1NativeType));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("/rschv1"));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == Hv1RunType && target.Name == ".ctor").ToArray());
        // HV-2, HV-3, HV-4, HV-5 M2's spawn and HV-6's shared host compose the same native adapter and baseline in their own runners.
        // Ordinal order: HumanActorBaselineRun, HumanActorCustomizePlusRun, HumanActorGlamourerRun, HumanActorPenumbraRun, HumanCatalogueSpawnRun,
        // HumanSharedActorRun.
        Assert.Equal(new[] { Hv1RunType, Hv4RunType, Hv3RunType, Hv2RunType, Hv5SpawnRunType, Hv6RunType },
            Plugin.Callers(target => target.Type == Hv1NativeType && target.Name == ".ctor").Select(caller => caller.Type).Order(StringComparer.Ordinal));
        Assert.All(Plugin.Callers(target => target.Type == Hv1NativeType && target.Name == ".ctor"), caller => Assert.Equal(".ctor", caller.Name));
        // Ordinal order: HumanActorBaselineRun, HumanActorCustomizePlusRun, HumanActorGlamourerRun, HumanActorPenumbraRun, HumanCatalogueSpawnRun,
        // HumanSharedActorRun.
        Assert.Equal(new[] { Hv1RunType, Hv4RunType, Hv3RunType, Hv2RunType, Hv5SpawnRunType, Hv6RunType },
            Plugin.ReferenceCallers(target => target.Type == Hv1BaselineType && target.Name == ".ctor").Select(caller => caller.Type)
                .Order(StringComparer.Ordinal));
        Assert.All(Plugin.ReferenceCallers(target => target.Type == Hv1BaselineType && target.Name == ".ctor"),
            caller => Assert.Equal(".ctor", caller.Name));
    }

    private const string Hv2RunType = "RSyncStageCraft.HumanActorPenumbraRun";
    private const string Hv2PenumbraType = "RSyncStageCraft.Adapters.HumanActorPenumbraIpc";
    private const string Hv2StageType = HumanPuppetNamespace + "HumanActorPenumbraStage";

    /// <summary>HV-2's Penumbra writes: Debug only, and only in its adapter. No redraw: HV-2 undraws and draws through the game.</summary>
    private static readonly string[] Hv2PenumbraWrites =
    [
        "CreateTemporaryCollection", "AssignTemporaryCollection", "DeleteTemporaryCollection", "AddTemporaryMod", "RemoveTemporaryMod",
    ];

    /// <summary>The caller is HV-2's adapter, or a type the compiler nests in it.</summary>
    private static bool InHv2Adapter(MethodName caller) =>
        caller.Type == Hv2PenumbraType || caller.Type.StartsWith(Hv2PenumbraType + "+", StringComparison.Ordinal);

    [Fact]
    public void TheHv2RunnerItsCommandAndItsPenumbraAdapterExistOnlyInDebug()
    {
        // HV-2: positive absence in Release, and in Debug one composition
        // site: the connection constructs the runner, and only the runner
        // constructs the Penumbra adapter and the stage. Every HV-2 Penumbra
        // call, read or write, is in that adapter.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(Hv2StageType) is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "IHumanActorPenumbra") is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv2RunType));
        Assert.Equal(Debug, Plugin.HasType(Hv2PenumbraType));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("/rschv2"));
        foreach (var subscriber in Hv2PenumbraWrites.Append("GetMetaManipulations"))
            Assert.Equal(Debug, Plugin.ReferencedTypeNames.Contains("Penumbra.Api.IpcSubscribers." + subscriber));
        // Neither build subscribes to Penumbra's redraw event: nothing waits on a redraw queued in Penumbra.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith("Penumbra.Api.IpcSubscribers.GameObjectRedrawn", StringComparison.Ordinal));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == Hv2RunType && target.Name == ".ctor").ToArray());
        // HV-3, HV-4, HV-5 M2's spawn and HV-6's shared host compose the same Penumbra adapter and stage in their own runners;
        // HV-5 M1's runner composes the adapter only, for its manipulations read (no stage, so no Penumbra write).
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv3RunType, ".ctor"), new MethodName(Hv2RunType, ".ctor"),
                new MethodName(Hv5RunType, ".ctor"), new MethodName(Hv5SpawnRunType, ".ctor"), new MethodName(Hv6RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv2PenumbraType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv3RunType, ".ctor"), new MethodName(Hv2RunType, ".ctor"),
                new MethodName(Hv5SpawnRunType, ".ctor"), new MethodName(Hv6RunType, ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == Hv2StageType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal)
                .ToArray());
        var metaCallers = Plugin.ReferenceCallers(target => target.Type == "Penumbra.Api.IpcSubscribers.GetMetaManipulations").ToArray();
        Assert.NotEmpty(metaCallers);
        Assert.All(metaCallers, caller => Assert.True(InHv2Adapter(caller), caller.ToString()));
    }

    private const string Hv3RunType = "RSyncStageCraft.HumanActorGlamourerRun";
    private const string Hv3GlamourerType = "RSyncStageCraft.Adapters.HumanActorGlamourerIpc";
    private const string Hv3StageType = HumanPuppetNamespace + "HumanActorGlamourerStage";

    /// <summary>HV-3's Glamourer state calls, by object index: Debug only, and only in its adapter.</summary>
    private static readonly string[] Hv3GlamourerCalls = ["UnlockState", "ApplyState", "GetState", "RevertState"];

    /// <summary>The caller is HV-3's adapter, or a type the compiler nests in it.</summary>
    private static bool InHv3Adapter(MethodName caller) =>
        caller.Type == Hv3GlamourerType || caller.Type.StartsWith(Hv3GlamourerType + "+", StringComparison.Ordinal);

    [Theory]
    [InlineData("ApplyState")]
    [InlineData("UnlockState")]
    [InlineData("GetState")]
    [InlineData("RevertState")]
    [InlineData("ApplyStateName")]
    [InlineData("UnlockStateName")]
    [InlineData("GetStateName")]
    [InlineData("GetStateBase64Name")]
    [InlineData("UnlockAll")]
    [InlineData("RevertStateName")]
    [InlineData("RevertToAutomation")]
    [InlineData("RevertToAutomationName")]
    [InlineData("ReapplyState")]
    [InlineData("ReapplyStateName")]
    [InlineData("ApplyDesign")]
    [InlineData("ApplyDesignName")]
    [InlineData("SetItem")]
    [InlineData("SetItemName")]
    [InlineData("SetMetaState")]
    [InlineData("SetMetaStateName")]
    [InlineData("DeletePlayerState")]
    public void NoBuildReferencesAGlamourerStateWrite(string subscriber)
    {
        if (DebugBuild() && Hv3GlamourerCalls.Contains(subscriber))
        {
            // Debug, HV-3 only: exactly this by-index subscriber (never its
            // by-name variant, which the other cases forbid in both builds),
            // called only by HV-3's adapter.
            Assert.Equal(new[] { "Glamourer.Api.IpcSubscribers." + subscriber }, Plugin.ReferencedTypeNames
                .Where(name => name.EndsWith("." + subscriber, StringComparison.Ordinal)).ToArray());
            var callers = Plugin.ReferenceCallers(target => target.Type == "Glamourer.Api.IpcSubscribers." + subscriber).ToArray();
            Assert.NotEmpty(callers);
            Assert.All(callers, caller => Assert.True(InHv3Adapter(caller), caller.ToString()));
            Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) &&
                target.Name == subscriber), caller => !InHv3Adapter(caller));
            Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Glamourer." + subscriber, StringComparison.Ordinal));
            return;
        }
        // H-12, both builds: no other state-writing Glamourer path, no
        // by-name call, no design application and no DeletePlayerState (P14):
        // the plugin names no such Glamourer.Api subscriber, calls no member
        // of one, and holds no such IPC label. Release has none of HV-3's.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.EndsWith("." + subscriber, StringComparison.Ordinal));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) &&
            (target.Type.EndsWith("." + subscriber, StringComparison.Ordinal) || target.Name == subscriber)));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Glamourer." + subscriber, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AddDesign")]
    [InlineData("GetDesignList")]
    [InlineData("GetDesignListExtended")]
    [InlineData("GetDesignBase64")]
    public void NoBuildUsesGlamourersSavedDesignLibrary(string subscriber)
    {
        // Cleanup 1: Load saved Glamourer designs, Capture design (state only)
        // and Make a copy are retired in both builds, with their adapters.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name == "Glamourer.Api.IpcSubscribers." + subscriber);
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == "Glamourer.Api.IpcSubscribers." + subscriber));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Glamourer." + subscriber, StringComparison.Ordinal));
        Assert.False(Plugin.HasType("RSyncStageCraft.Adapters.DalamudGlamourerDesignIpc"));
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Null(client.GetType("RSyncStageCraft.Core.Appearance.AppearanceCopier"));
        Assert.Null(client.GetType("RSyncStageCraft.Core.Appearance.IGlamourerDesignIpc"));
        foreach (var label in new[] { "Load saved Glamourer designs", "Capture design (state only)", "Create the copy" })
            Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(label, StringComparison.Ordinal));
    }

    [Fact]
    public void EveryGlamourerSubscriberReferencedIsOnTheAllowlistAndNoneIsAnEvent()
    {
        // An allowlist, not only a denylist: any other Glamourer.Api
        // subscriber (a write, a by-name call, an event) fails.
        const string prefix = "Glamourer.Api.IpcSubscribers.";
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            // Cleanup 1: the saved-design library calls (AddDesign, GetDesignList,
            // GetDesignListExtended, GetDesignBase64) are gone from both builds.
            "ApiVersion", "GetStateBase64",
        };
        if (DebugBuild())
        {
            allowed.Add("CanUnlock");
            allowed.UnionWith(Hv3GlamourerCalls);
        }
        var referenced = Plugin.ReferencedTypeNames.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => name[prefix.Length..]).ToArray();
        Assert.NotEmpty(referenced);
        Assert.DoesNotContain(referenced, name => !allowed.Contains(name));
        // No build subscribes to a Glamourer event: no RSC code runs inside a Glamourer call.
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) && target.Name == "Subscriber"));
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith("Glamourer.", StringComparison.Ordinal) &&
            (name.Contains("StateChanged", StringComparison.Ordinal) || name.Contains("StateFinalized", StringComparison.Ordinal) ||
             name.Contains("GPoseChanged", StringComparison.Ordinal) || name.Contains("EventSubscriber", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheHv3RunnerItsCommandAndItsGlamourerAdapterExistOnlyInDebug()
    {
        // HV-3: positive absence in Release, and in Debug one composition
        // site: the connection constructs the runner, and only the runner
        // constructs the Glamourer adapter and stage. The adapter reads no
        // state as base64 and makes no design call.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(Hv3StageType) is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "IHumanActorGlamourer") is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv3RunType));
        Assert.Equal(Debug, Plugin.HasType(Hv3GlamourerType));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("/rschv3"));
        foreach (var subscriber in Hv3GlamourerCalls)
            Assert.Equal(Debug, Plugin.ReferencedTypeNames.Contains("Glamourer.Api.IpcSubscribers." + subscriber));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == Hv3RunType && target.Name == ".ctor").ToArray());
        // HV-4, HV-5 M2's spawn and HV-6's shared host compose the same Glamourer adapter and stage in their own runners; HV-5 M1's
        // runner composes the adapter only, for its structured state read with key 0 (no stage, so no Glamourer write).
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv3RunType, ".ctor"), new MethodName(Hv5RunType, ".ctor"),
                new MethodName(Hv5SpawnRunType, ".ctor"), new MethodName(Hv6RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv3GlamourerType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv3RunType, ".ctor"), new MethodName(Hv5SpawnRunType, ".ctor"),
                new MethodName(Hv6RunType, ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == Hv3StageType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal)
                .ToArray());
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) &&
            (target.Type.Contains("Base64", StringComparison.Ordinal) || target.Type.Contains("Design", StringComparison.Ordinal))), InHv3Adapter);
    }

    private const string Hv4RunType = "RSyncStageCraft.HumanActorCustomizePlusRun";
    private const string Hv4CustomizePlusType = "RSyncStageCraft.Adapters.HumanActorCustomizePlusIpc";
    private const string Hv4StageType = HumanPuppetNamespace + "HumanActorCustomizePlusStage";

    /// <summary>HV-4's Customize+ labels beyond T3-1's reads: Debug only.</summary>
    private static readonly string[] Hv4CustomizePlusLabels =
    [
        "CustomizePlus.Profile.SetTemporaryProfileOnCharacter", "CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId",
    ];

    [Fact]
    public void TheHv4RunnerItsCommandAndItsCustomizePlusAdapterExistOnlyInDebug()
    {
        // HV-4: positive absence in Release, and in Debug one composition
        // site: the connection constructs the runner, and only the runner
        // constructs the Customize+ adapter and stage.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(Hv4StageType) is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "IHumanActorCustomizePlus") is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv4RunType));
        Assert.Equal(Debug, Plugin.HasType(Hv4CustomizePlusType));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("/rschv4"));
        foreach (var label in Hv4CustomizePlusLabels)
            Assert.Equal(Debug, Plugin.UserStrings.Contains(label));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == Hv4RunType && target.Name == ".ctor").ToArray());
        // HV-5 M2's spawn and HV-6's shared host compose the same Customize+ adapter and stage in their own runners; HV-5 M3's capture constructs the adapter
        // for its profile read only, and no stage.
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv5RunType, ".ctor"), new MethodName(Hv5SpawnRunType, ".ctor"),
                new MethodName(Hv6RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv4CustomizePlusType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv5SpawnRunType, ".ctor"), new MethodName(Hv6RunType, ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == Hv4StageType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal)
                .ToArray());
    }

    private const string Hv5RunType = "RSyncStageCraft.HumanCatalogueRun";

    /// <summary>HV-5 M1's Client types: the catalogue's label, entry, store, planner and capture.</summary>
    private static readonly string[] Hv5ClientTypes =
    [
        HumanPuppetNamespace + "HumanCatalogueLabel", HumanPuppetNamespace + "HumanCatalogueEntry", HumanPuppetNamespace + "HumanCatalogueEntryCodec",
        HumanPuppetNamespace + "HumanCatalogueStore", HumanPuppetNamespace + "HumanCataloguePlanner", HumanPuppetNamespace + "HumanCatalogueCapture",
        // HV-5 M3: the owner-approved Customize+ profile.
        HumanPuppetNamespace + "HumanCatalogueProfile", HumanPuppetNamespace + "HumanCatalogueProfileReader",
        HumanPuppetNamespace + "IHumanCatalogueProfileReads", HumanPuppetNamespace + "HumanCatalogueProfileAnswer",
        HumanPuppetNamespace + "HumanCatalogueProfileCounts", HumanPuppetNamespace + "HumanCatalogueProfileRead",
        HumanPuppetNamespace + "HumanCatalogueCaptureCommand", HumanPuppetNamespace + "HumanCustomizePlusPayload",
    ];

    /// <summary>HV-5 M3's one new Customize+ label (owner decision D-M3-2).</summary>
    private const string ProfileContentLabel = "CustomizePlus.Profile.GetByUniqueId";

    [Fact]
    public void TheHv5CatalogueRunnerItsCommandAndItsCatalogueExistOnlyInDebug()
    {
        // HV-5 M1: positive absence in Release, and in Debug one composition
        // site: the connection constructs the runner. The runner constructs no
        // stage, baseline or native backend: its capture spawns and applies
        // nothing. HV-5 M2's spawn is its own runner (the next test).
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in Hv5ClientTypes)
            Assert.Equal(Debug, client.GetType(type) is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv5RunType));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("/rschv5"));
        Assert.Equal(Debug, Plugin.HasMethod(Hv3GlamourerType, "StateJson"));
        // HV-5 M3 (D-M3-2): the profile content read's label is present only in Debug (the compiler stores a literal once, so this
        // is presence, not a count of uses); no other label begins with it, and Customize+'s private method name is not a label.
        // Its one subscriber is the adapter's field; the field is used only by ActiveProfile (reviewed; no IL field check here).
        Assert.Equal(Debug, Plugin.UserStrings.Contains(ProfileContentLabel));
        Assert.Equal(Debug, Plugin.HasField(Hv4CustomizePlusType, "profileContent"));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith(ProfileContentLabel, StringComparison.Ordinal) && value != ProfileContentLabel);
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("CustomizePlus.Profile.GetProfileByUniqueId", StringComparison.Ordinal));
        Assert.Equal(Debug, Plugin.HasMethod(Hv4CustomizePlusType, "ActiveProfile"));
        Assert.Equal(Debug, Plugin.HasMethod("RSyncStageCraft.Adapters.HumanPuppetNativeBackend", "SkeletonBoneNames"));
        // In the Client, outside the options record itself, only the catalogue
        // planner's static constructor builds capture options (skeleton group
        // and deformer on, for its own plan), and only in Debug.
        const string options = "RSyncStageCraft.Core.Appearance.AppearanceCaptureOptions";
        Assert.Equal(Debug ? new[] { new MethodName(HumanPuppetNamespace + "HumanCataloguePlanner", ".cctor") } : Array.Empty<MethodName>(),
            Client.Callers(target => target.Type == options && target.Name == ".ctor").Where(caller => caller.Type != options).ToArray());
        // The skeleton group planner is Client-internal: the plugin never calls it, in either build.
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "PlanSkeletonGroupAsync"));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == Hv5RunType && target.Name == ".ctor").ToArray());
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == Hv1BaselineType || target.Type == Hv2StageType ||
            target.Type == Hv3StageType || target.Type == Hv4StageType), caller => caller.Type.StartsWith(Hv5RunType, StringComparison.Ordinal));
        // Every plugin adapter member the runner (or what the compiler nests in
        // it) calls is on this read-only allowlist: no stage, write, spawn,
        // native write or collection member is reachable from it. HV-5 M3: the
        // only Customize+ member is the adapter's constructor; its profile reads
        // are reached only through the Client's profile reader.
        static bool InHv5Run(MethodName caller) => caller.Type.StartsWith(Hv5RunType, StringComparison.Ordinal);
        var allowed = new HashSet<MethodName>
        {
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", ".ctor"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "PenumbraState"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GlamourerState"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GetModDirectory"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GetGameObjectResourcePaths"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GetStateBase64"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", ".ctor"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "LocalPlayer"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "IsStill"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "CharacterRace"),
            new(Hv2PenumbraType, ".ctor"),
            new(Hv2PenumbraType, "MetaManipulations"),
            new(Hv3GlamourerType, ".ctor"),
            new(Hv3GlamourerType, "StateJson"),
            new("RSyncStageCraft.Adapters.HumanPuppetNativeBackend", "SkeletonSummary"),
            new("RSyncStageCraft.Adapters.HumanPuppetNativeBackend", "SkeletonBoneNames"),
            new(Hv4CustomizePlusType, ".ctor"),
            new("RSyncStageCraft.Adapters.DalamudGameVersion", "Read"),
        };
        var adapterCalls = Plugin.CalledBy(InHv5Run).Where(target => target.Type.StartsWith("RSyncStageCraft.Adapters.", StringComparison.Ordinal))
            .Distinct().ToArray();
        Assert.DoesNotContain(adapterCalls, target => !allowed.Contains(target));
        Assert.Contains(new MethodName(Hv2PenumbraType, "MetaManipulations"), adapterCalls);
        Assert.Contains(new MethodName(Hv3GlamourerType, "StateJson"), adapterCalls);
        // The runner reaches Penumbra, Glamourer and Customize+ only through those adapters.
        Assert.DoesNotContain(Plugin.CalledBy(InHv5Run), target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal));
        // Only the runner (and what the compiler nests in it) calls the structured state read.
        var structured = Plugin.Callers(target => target.Type == Hv3GlamourerType && target.Name == "StateJson").ToArray();
        Assert.NotEmpty(structured);
        Assert.All(structured, caller => Assert.StartsWith(Hv5RunType, caller.Type, StringComparison.Ordinal));
        // HV-5 M3: the plugin never calls the profile read itself; in the Client only the profile reader does, and only the
        // capture's runner (and what the compiler nests in it) calls the reader and the bone-name read.
        Assert.Empty(Plugin.Callers(target => target.Name == "ActiveProfile"));
        Assert.Equal(new[] { new MethodName(HumanPuppetNamespace + "HumanCatalogueProfileReader", "Read") },
            Client.Callers(target => target.Name == "ActiveProfile").Distinct().ToArray());
        var readers = Plugin.Callers(target => target.Type == HumanPuppetNamespace + "HumanCatalogueProfileReader" ||
            target.Name == "SkeletonBoneNames").ToArray();
        Assert.NotEmpty(readers);
        Assert.All(readers, caller => Assert.StartsWith(Hv5RunType, caller.Type, StringComparison.Ordinal));
    }

    private const string Hv5SpawnRunType = "RSyncStageCraft.HumanCatalogueSpawnRun";

    /// <summary>HV-5 M2's Client types: the plan, the entry's Glamourer state, the holds, the journal, the session and the preparation.</summary>
    private static readonly string[] Hv5SpawnClientTypes =
    [
        HumanPuppetNamespace + "HumanActorSpawnPlan", HumanPuppetNamespace + "HumanGlamourerPayload", HumanPuppetNamespace + "HumanGlamourerComparison",
        HumanPuppetNamespace + "HumanCatalogueHold", HumanPuppetNamespace + "HumanCatalogueJournal", HumanPuppetNamespace + "HumanCatalogueHoldSet",
        HumanPuppetNamespace + "HumanCatalogueSpawnSession", HumanPuppetNamespace + "HumanCatalogueSpawnPreparation",
        HumanPuppetNamespace + "HumanCatalogueSkeletonSummary", HumanPuppetNamespace + "IHumanActorShowCheck",
        HumanPuppetNamespace + "HumanCatalogueDeformerRecheck", HumanPuppetNamespace + "HumanCatalogueSpawnCommand",
        HumanPuppetNamespace + "HumanCatalogueRetentionMarker", HumanPuppetNamespace + "HumanGlamourerComparisonResult",
        HumanPuppetNamespace + "HumanCustomizeInitialization",
    ];

    [Fact]
    public void TheHv5SpawnRunnerAndItsHoldsExistOnlyInDebug()
    {
        // HV-5 M2: positive absence in Release. In Debug one composition site:
        // HV-5's runner constructs the spawn runner, which alone composes the
        // HV-4 stages for an entry; only the hold set detaches a handle (D13 a).
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in Hv5SpawnClientTypes)
            Assert.Equal(Debug, client.GetType(type) is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv5SpawnRunType));
        Assert.Equal(Debug, Plugin.HasMethod(Hv3GlamourerType, "GetStateJson"));
        // The spawn reads no Customize+ profile content (HV-5 M3's read is the capture's alone; the previous test).
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith(Hv5SpawnRunType, StringComparison.Ordinal)),
            target => target.Name is "ActiveProfile" or "SkeletonBoneNames" || target.Type == HumanPuppetNamespace + "HumanCatalogueProfileReader");
        var detachers = Client.ReferenceCallers(target => target.Name == "SetHandleAsInvalid").ToArray();
        Assert.Equal(Debug ? new[] { new MethodName(HumanPuppetNamespace + "HumanCatalogueHoldSet", "DetachHandle") } : Array.Empty<MethodName>(),
            detachers);
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "SetHandleAsInvalid"));
        // U-4 (r2): the read-only draw-object read exists only in Debug.
        Assert.Equal(Debug, Plugin.HasMethod("RSyncStageCraft.Adapters.HumanPuppetNativeBackend", "HumanDrawObject"));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv5SpawnRunType && target.Name == ".ctor").ToArray());
        // Only the spawn runner and HV-6's shared host (and what the compiler nests in them) hand the draw-object read to a plan.
        var drawReaders = Plugin.Callers(target => target.Type == "RSyncStageCraft.Adapters.HumanPuppetNativeBackend" &&
            target.Name == "HumanDrawObject").ToArray();
        Assert.NotEmpty(drawReaders);
        Assert.All(drawReaders, caller => Assert.True(caller.Type.StartsWith(Hv5SpawnRunType, StringComparison.Ordinal) ||
            caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal), caller.ToString()));
        // The entry's structured state is read back only through the Glamourer stage, and the adapter's key-0 read.
        Assert.Equal(new[] { new MethodName(Hv3GlamourerType, "StateJson") },
            Plugin.Callers(target => target.Type == Hv3GlamourerType && target.Name == "GetStateJson").ToArray());
        // The spawn runner reaches Penumbra, Glamourer and Customize+ only through the adapters.
        static bool InSpawnRun(MethodName caller) => caller.Type.StartsWith(Hv5SpawnRunType, StringComparison.Ordinal);
        Assert.DoesNotContain(Plugin.CalledBy(InSpawnRun), target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal));
    }

    private const string Hv4WorldDataType = "RSyncStageCraft.Adapters.HumanActorWorldData";

    [Fact]
    public void TheHomeWorldWriteAndW3sReadsExistOnlyInDebugAndOnlyTheSpawnWrites()
    {
        // HV-4 r1c: positive absence in Release. In Debug, only the baseline's
        // spawn calls the home world write, no plugin method calls it, only the
        // native adapter implements it, and only the HV-4 runner, HV-5 M2's
        // spawn runner and HV-6's shared host construct the World reads. That the spawn writes only in the HV-4 composition is a
        // runtime branch, proved by the synthetic tests, not here.
        const string backend = HumanPuppetNamespace + "IHumanActorBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(backend)?.GetMethod("WriteHomeWorld") is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "HumanActorW3") is not null);
        Assert.Equal(Debug, client.GetType(HumanPuppetNamespace + "IHumanActorWorldSource") is not null);
        Assert.Equal(Debug, Plugin.HasMethod(Hv1NativeType, "WriteHomeWorld"));
        Assert.Equal(Debug, Plugin.HasType(Hv4WorldDataType));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "WriteHomeWorld"));
        if (!DebugBuild())
        {
            Assert.Empty(Client.Callers(target => target.Name == "WriteHomeWorld"));
            return;
        }
        // The write sits in a lambda inside the spawn: the caller is the spawn's compiler-generated method.
        var writer = Assert.Single(Client.Callers(target => target.Name == "WriteHomeWorld"));
        Assert.StartsWith(Hv1BaselineType, writer.Type, StringComparison.Ordinal);
        Assert.StartsWith("<Spawn>", writer.Name, StringComparison.Ordinal);
        Assert.Equal(new[] { new MethodName(Hv4RunType, ".ctor"), new MethodName(Hv5SpawnRunType, ".ctor"), new MethodName(Hv6RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv4WorldDataType && target.Name == ".ctor").OrderBy(caller => caller.Type, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public void TheIdentityWriteExistsOnlyInDebugAndOnlyTheSpawnWrites()
    {
        // HV-6 G8 r1: positive absence in Release. In Debug, only the baseline's spawn calls the whole-customize write,
        // no plugin method calls it and only the native adapter implements it. The name is matched on the HV-1 backend
        // and the native adapter only: the stage-3 puppet's own WriteIdentity (another port) is a different method.
        // That it runs only with a plan, after the copies and before the first draw, is a runtime branch, proved by
        // the synthetic tests, not here.
        const string backend = HumanPuppetNamespace + "IHumanActorBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(backend)?.GetMethod("WriteAppearance") is not null);
        Assert.Null(client.GetType(backend)?.GetMethod("WriteIdentity"));
        Assert.Equal(Debug, Plugin.HasMethod(Hv1NativeType, "WriteAppearance"));
        Assert.False(Plugin.HasMethod(Hv1NativeType, "WriteIdentity"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "WriteAppearance"));
        if (!DebugBuild())
        {
            Assert.Empty(Client.Callers(target => target.Name == "WriteAppearance"));
            return;
        }
        var writer = Assert.Single(Client.Callers(target => target.Type == backend && target.Name == "WriteAppearance"));
        Assert.StartsWith(Hv1BaselineType, writer.Type, StringComparison.Ordinal);
        Assert.StartsWith("<Spawn>", writer.Name, StringComparison.Ordinal);
        Assert.Equal(writer, Assert.Single(Client.Callers(target => target.Name == "WriteAppearance")));
    }

    [Fact]
    public void TheDrawnMoveExistsOnlyInDebugAndOnlyTheMoveWritesIt()
    {
        // I1 r3 (T-I1's movement STOP): positive absence in Release. In Debug, only the baseline's move calls the
        // draw object's placement write, no plugin method calls it, and only the native adapter implements it, so
        // the spawn's placement before the first draw never writes a draw object. That the move writes it only
        // while a human draw object exists, and reads it back, is a runtime branch, proved by the synthetic tests.
        const string backend = HumanPuppetNamespace + "IHumanActorBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Equal(Debug, client.GetType(backend)?.GetMethod("PlaceDrawn") is not null);
        Assert.Equal(Debug, client.GetType(backend)?.GetMethod("ReadDrawnPlacement") is not null);
        Assert.Equal(Debug, Plugin.HasMethod(Hv1NativeType, "PlaceDrawn"));
        Assert.Equal(Debug, Plugin.HasMethod(Hv1NativeType, "ReadDrawnPlacement"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "PlaceDrawn"));
        if (!DebugBuild())
        {
            Assert.Empty(Client.Callers(target => target.Name == "PlaceDrawn"));
            return;
        }
        // The write sits in a lambda inside the move: the caller is the move's compiler-generated method.
        var writer = Assert.Single(Client.Callers(target => target.Type == backend && target.Name == "PlaceDrawn"));
        Assert.StartsWith(Hv1BaselineType, writer.Type, StringComparison.Ordinal);
        Assert.StartsWith("<Move>", writer.Name, StringComparison.Ordinal);
        Assert.Equal(writer, Assert.Single(Client.Callers(target => target.Name == "PlaceDrawn")));
    }

    [Fact]
    public void TheSharedActorLimitIsComposedOnlyInDebug()
    {
        // Coexistence: the creature host's other-actor count and its release notice are Release-compiled
        // (ActorLocalObjectHost is Client code) with a default that counts none. Only a Debug build passes the
        // shared human's places, from the plugin's composition, and calls the notice, from its frame.
        const string host = "RSyncStageCraft.Core.Actors.ActorLocalObjectHost";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(host)?.GetMethod("OtherActorReleased"));
        var released = Plugin.ReferenceCallers(target => target.Type == host && target.Name == "OtherActorReleased").ToArray();
        var occupied = Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_Occupied").ToArray();
        // C1 r1: the creature host's unresolved places are read by the plugin only for the Debug human admission.
        Assert.NotNull(client.GetType(host)?.GetProperty("UnresolvedPlaces"));
        var unresolved = Plugin.ReferenceCallers(target => target.Type == host && target.Name == "get_UnresolvedPlaces").ToArray();
        Assert.Equal(Debug, Plugin.HasMethod(Hv6RunType, "get_Occupied"));
        if (!DebugBuild())
        {
            Assert.Empty(released);
            Assert.Empty(occupied);
            Assert.Empty(unresolved);
            return;
        }
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", "OnFrameworkUpdate") }, released);
        Assert.NotEmpty(occupied);
        Assert.All(occupied, caller => Assert.StartsWith("RSyncStageCraft.PluginConnection", caller.Type, StringComparison.Ordinal));
        Assert.NotEmpty(unresolved);
        Assert.All(unresolved, caller => Assert.StartsWith("RSyncStageCraft.PluginConnection", caller.Type, StringComparison.Ordinal));
    }

    private const string Hv6RunType = "RSyncStageCraft.HumanSharedActorRun";

    /// <summary>HV-6's Client types: the facts, the package and its builder, the received entry, the preparation and the steps.</summary>
    private static readonly string[] Hv6ClientTypes =
    [
        HumanPuppetNamespace + "HumanSharedFacts", HumanPuppetNamespace + "HumanSharedPackage", HumanPuppetNamespace + "HumanSharedPackageBuilder",
        HumanPuppetNamespace + "HumanSharedEntry", HumanPuppetNamespace + "HumanSharedSpawnPreparation", HumanPuppetNamespace + "HumanSharedCommand",
        HumanPuppetNamespace + "HumanSharedStep", HumanPuppetNamespace + "HumanSharedPublisher",
    ];

    private const string HostPortType = "RSyncStageCraft.Core.Actors.IHumanActorHostPort";
    private const string UnavailableHostType = "RSyncStageCraft.Core.Actors.UnavailableHumanActorHost";

    [Fact]
    public void TheProtocol7HumanHostPortExistsInBothBuildsAndReleaseDrawsNothing()
    {
        // Both builds receive protocol 7's shared humans into the desired set and tick a host; the connection
        // binds the Release host, which draws nothing, and a Debug dev plugin may replace it with HV-6's.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(HostPortType));
        Assert.NotNull(client.GetType(UnavailableHostType));
        Assert.NotNull(client.GetType("RSyncStageCraft.Core.Receiver.HumanActorDesiredSet"));
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == UnavailableHostType && target.Name == ".ctor").ToArray());
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HostPortType && target.Name == "Tick"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection");
        // Release: no plugin type implements the port; the human sends are compiled out of the editor.
        var editor = client.GetType("RSyncStageCraft.Core.Furniture.FurnitureEditor")!;
        Assert.Equal(Debug, editor.GetMethod("PlaceHumanAsync") is not null);
        Assert.Equal(Debug, editor.GetMethod("SetHumanTransformAsync") is not null);
        if (!DebugBuild())
        {
            Assert.Empty(Plugin.ReferenceCallers(target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync"));
            Assert.False(Plugin.HasType(Hv6RunType));
        }
    }

    [Fact]
    public void TheHv6SharedHumanHostAndItsStepsExistOnlyInDebug()
    {
        // HV-6: positive absence in Release. In Debug one composition site:
        // HV-5's runner constructs the shared host, which alone composes its
        // stages and sends the human creates and transforms.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in Hv6ClientTypes)
            Assert.Equal(Debug, client.GetType(type) is not null);
        Assert.Equal(Debug, Plugin.HasType(Hv6RunType));
        Assert.Equal(Debug, Plugin.HasType("RSyncStageCraft.HumanSharedServices"));
        Assert.Equal(Debug, Plugin.UserStrings.Contains("RSC HV-6"));
        if (!DebugBuild())
            return;
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv6RunType && target.Name == ".ctor").ToArray());
        static bool InHv6Run(MethodName caller) => caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal);
        var senders = Plugin.ReferenceCallers(target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync").ToArray();
        Assert.NotEmpty(senders);
        Assert.All(senders, caller => Assert.True(InHv6Run(caller), caller.ToString()));
        // The host reaches Penumbra, Glamourer and Customize+ only through the adapters.
        Assert.DoesNotContain(Plugin.CalledBy(InHv6Run), target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal));
        // It reads no Customize+ profile content, no bone names and captures nothing: the profile it applies is the bundle's.
        Assert.DoesNotContain(Plugin.CalledBy(InHv6Run), target => target.Name is "ActiveProfile" or "SkeletonBoneNames" ||
            target.Type == HumanPuppetNamespace + "HumanCatalogueProfileReader" || target.Type == HumanPuppetNamespace + "HumanCatalogueCapture");
        // It never uses the W1 receiver's hold (it holds through the appearance cache).
        Assert.DoesNotContain(Plugin.CalledBy(InHv6Run), target => target.Name == "HoldBundleAsync");
    }

    private static readonly string[] I1ClientTypes =
    [
        HumanPuppetNamespace + "HumanUploadGate", HumanPuppetNamespace + "HumanLookUploadStatus", HumanPuppetNamespace + "HumanLookUploadOutcome",
        HumanPuppetNamespace + "HumanLookRow", HumanPuppetNamespace + "HumanLookCatalogue", HumanPuppetNamespace + "HumanCoexistence",
        HumanPuppetNamespace + "HumanActorsHere", HumanPuppetNamespace + "HumanHostStatusKind", HumanPuppetNamespace + "HumanHostObjectStatus",
        HumanPuppetNamespace + "HumanHostStatusSnapshot", HumanPuppetNamespace + "HumanHostStatusInputs", HumanPuppetNamespace + "HumanHostStatus",
        HumanPuppetNamespace + "HumanGizmoPhase", HumanPuppetNamespace + "HumanGizmoView", HumanPuppetNamespace + "HumanGizmoController",
        HumanPuppetNamespace + "HumanActorDraft", HumanPuppetNamespace + "HumanActorDraftApply",
        HumanPuppetNamespace + "HumanPlaceGuard", HumanPuppetNamespace + "HumanLookSelection",
        HumanPuppetNamespace + "HumanLookUploadPublishStatus", HumanPuppetNamespace + "HumanLookUploadPublishOutcome",
        HumanPuppetNamespace + "HumanLookUploadPublish",
    ];

    private static readonly string[] I1UiTypes =
    [
        "RSyncStageCraft.Ui.HumanActorsSection", "RSyncStageCraft.Ui.HumanGizmoOverlay", "RSyncStageCraft.Ui.HumanLookChoice",
        "RSyncStageCraft.Ui.HumanLookControls",
    ];

    [Fact]
    public void TheHumanActorsWorkflowExistsOnlyInDebug()
    {
        // I1: positive absence in Release, for the client helpers, the UI and the connection's members.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in I1ClientTypes)
            Assert.Equal(Debug, client.GetType(type) is not null);
        foreach (var type in I1UiTypes)
            Assert.Equal(Debug, Plugin.HasType(type));
        Assert.Equal(Debug, Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanShared"));
        Assert.Equal(Debug, Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanGizmo"));
        Assert.Equal(Debug, Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanLooks"));
        Assert.Equal(Debug, Plugin.HasField("RSyncStageCraft.Ui.ActorWindow", "humans"));
        Assert.Equal(Debug, Plugin.HasField("RSyncStageCraft.Ui.AppearanceWindow", "formats"));
        Assert.Equal(Debug, Plugin.HasField("RSyncStageCraft.Ui.PluginUi", "humanGizmoOverlay"));
        Assert.Equal(Debug, Plugin.HasMethod(Hv6RunType, "PlaceLookAsync"));
        Assert.Equal(Debug, Plugin.HasMethod(Hv6RunType, "get_HostStatus"));
        foreach (var text in new[] { "Human actors", "Place human here", "Upload & Publish", "Use in Actors", "Load my human looks",
                     "Save as human look", "Load saved looks" })
            Assert.Equal(Debug, Plugin.UserStrings.Contains(text));
        // UI 1: the "(Debug)" section titles and the r0 title "Place a human" are gone from both builds.
        // Upload & Publish replaced the "Upload entry" button in both builds.
        foreach (var text in new[] { "Human actors (Debug)", "Human looks (Debug)", "Place a human", "Upload entry" })
            Assert.False(Plugin.UserStrings.Contains(text), text);
        // Release keeps its upload path's default manifest read (format 1 only) and its unavailable human host.
        if (!DebugBuild())
            Assert.Empty(Plugin.ReferenceCallers(target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync"));
    }

    [Fact]
    public void TheActorsTabComposesOneActorsHereListThenHumanActorsThenTheCollapsedNonHumanBrowser()
    {
        // UI 1: the creature browser is drawn only under the Non-Human header (both builds).
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        // ImGui is an external API: its calls are member references, read through ReferenceCallers.
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "CollapsingHeader"),
            caller => caller.Type == actors && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == actors && target.Name == "DrawCatalogue"),
            caller => caller.Type == actors && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ActorsHereCounts" && target.Name == "Text"),
            caller => caller.Type == actors && caller.Name == "DrawPlaced");
        // UI 2: the selected actor's part is one method, drawn by this tab and by Scene here.
        foreach (var caller in new[] { "DrawPlaced", "DrawSelectedHere" })
            Assert.Contains(Plugin.Callers(target => target.Type == actors && target.Name == "DrawSelection"),
                method => method.Type == actors && method.Name == caller);
        // The old separate human section is gone; its parts are drawn by the Actors tab (Debug only).
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.HumanActorsSection", "Draw"));
        if (!DebugBuild()) return;
        const string section = "RSyncStageCraft.Ui.HumanActorsSection";
        foreach (var (part, caller) in new[] { ("Begin", "Draw"), ("DrawStatus", "DrawMessages"), ("DrawPlace", "Draw"),
                     ("SyncSelection", "DrawPlaced"), ("DrawRows", "DrawPlaced"), ("DrawSelected", "DrawSelection"),
                     ("Begin", "DrawSelectedHere"), ("SyncSelection", "DrawSelectedHere") })
            Assert.Contains(Plugin.Callers(target => target.Type == section && target.Name == part),
                method => method.Type == actors && method.Name == caller);
        // In the Actors tab the human gizmo's pump is called from Begin only (the overlay keeps its own call).
        // The controller is in the Client assembly: its calls are member references, read through ReferenceCallers.
        Assert.Equal(new[] { new MethodName(section, "Begin") },
            Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "Pump")
                .Where(method => method.Type.StartsWith(section, StringComparison.Ordinal) || method.Type.StartsWith(actors, StringComparison.Ordinal))
                .Distinct().ToArray());
    }

    [Fact]
    public void SceneHereEditsInPlaceWithTheTabsOwnEditorsAndTheFurnitureCatalogueIsCollapsedBelowThePlacedObjects()
    {
        // UI 2 item 1: Scene here draws the furniture and actor tabs' own editors; Open in its tab keeps the tab switch.
        const string scene = "RSyncStageCraft.Ui.SceneHereTab";
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "DrawSelectedHere"),
            caller => caller.Type == scene && caller.Name == "DrawEditor");
        Assert.Contains(Plugin.Callers(target => target.Type == actors && target.Name == "DrawSelectedHere"),
            caller => caller.Type == scene && caller.Name == "DrawEditor");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.MainWindowNavigation" && target.Name == "RequestSelect"),
            caller => caller.Type == scene && caller.Name == "DrawEditor");
        // A row click selects in place: the editor's button is Scene here's only tab switch.
        Assert.All(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.MainWindowNavigation" && target.Name == "RequestSelect")
                .Where(caller => caller.Type.StartsWith(scene, StringComparison.Ordinal)),
            caller => Assert.Equal(new MethodName(scene, "DrawEditor"), caller));
        foreach (var (target, caller) in new[] { ("DrawProperties", "DrawSelectedHere"), ("DrawLightProperties", "DrawSelectedHere"),
                     ("DrawProperties", "DrawPlaced"), ("DrawLightProperties", "DrawPlaced") })
            Assert.Contains(Plugin.Callers(method => method.Type == furniture && method.Name == target),
                method => method.Type == furniture && method.Name == caller);
        Assert.Contains("Open in its tab", Plugin.UserStrings);
        // UI 2 item 2: the catalogue is under a header, and Place light is drawn by the tab itself, not by the catalogue's selection.
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "CollapsingHeader"),
            caller => caller.Type == furniture && caller.Name == "Draw");
        Assert.Equal(new[] { new MethodName(furniture, "Draw") },
            Plugin.Callers(target => target.Type == furniture && target.Name == "DrawCatalogue").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName(furniture, "Draw") },
            Plugin.Callers(target => target.Type == furniture && target.Name == "DrawPlaceLight").Distinct().ToArray());
        // UI 2 item 8: Place actor here is drawn by the catalogue before its results.
        Assert.Contains(Plugin.Callers(target => target.Type == actors && target.Name == "DrawCatalogueSelection"),
            caller => caller.Type == actors && caller.Name == "DrawCatalogue");
    }

    [Fact]
    public void OneShowGizmoToggleReplacesTheModeRadiosAndTheGizmosAreComposedCombined()
    {
        // UI 3 items 2 and 3: no mode radios; every gizmo controller is composed in the combined mode.
        Assert.Contains("Show gizmo", Plugin.UserStrings);
        Assert.DoesNotContain("Move and turn", Plugin.UserStrings);
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.GizmoModes", "Radios"));
        foreach (var editor in new[] { "RSyncStageCraft.Ui.ActorWindow", "RSyncStageCraft.Ui.FurnitureWindow" })
            Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.GizmoModes" && target.Name == "Toggle"),
                caller => caller.Type == editor && caller.Name == "DrawGizmoControls");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "SetMode"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
        // The toggle never sets a mode from the UI.
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Name == "SetMode"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        // Hiding during a drag discards it through the existing cancel (EndDrag would commit it).
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "Cancel"),
            caller => caller.Type == "RSyncStageCraft.Ui.FurnitureGizmoOverlay" && caller.Name == "Draw");
        if (!DebugBuild()) return;
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.GizmoModes" && target.Name == "Toggle"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "SetMode"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
    }

    [Fact]
    public void FurnitureAndLightDeletionTakesTwoClicksAndResetsLikeActors()
    {
        // UI 3 items 4 and 5: the existing delete command behind Confirm delete, reset by the per-frame observation.
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string confirmation = "RSyncStageCraft.Ui.ActorDeleteConfirmation";
        foreach (var editor in new[] { "DrawProperties", "DrawLightProperties" })
            Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "Draw"),
                caller => caller.Type == furniture && caller.Name == editor);
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.PluginUi" && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "ObserveSelection"),
            caller => caller.Type == furniture && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "PlacedHere"),
            caller => caller.Type == furniture && caller.Name == "ObserveSelection");
        // Item 1: Place where I stand is drawn by the catalogue (under its search).
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "DrawCatalogueSelection"),
            caller => caller.Type == furniture && caller.Name == "DrawCatalogue");
        // Item 6: Facing and Scale are value bars (the chevron field is gone).
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.ScrubControls", "Facing"));
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ScrubControls" && target.Name == "FacingBar"),
            caller => caller.Type == furniture && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ScrubControls" && target.Name == "Bar"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "DrawProperties");
    }

    [Fact]
    public void ApplyAndResetAreReplacedByApplyOnReleaseAndUndoRedoInEveryEditor()
    {
        // UI 3 r2: each finished field commits once; an editor that is not drawn discards its edit (EditCommitSessionTests).
        // UI 3 r1: no Apply or Reset; Undo and Redo in each action row; finished fields commit through EditCommitSession.
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        const string session = "RSyncStageCraft.Core.Furniture.EditCommitSession";
        const string history = "RSyncStageCraft.Core.Furniture.TransformHistory";
        Assert.DoesNotContain("Apply", Plugin.UserStrings);
        Assert.DoesNotContain("Reset", Plugin.UserStrings);
        Assert.DoesNotContain("Not applied yet.", Plugin.UserStrings);
        Assert.Contains("Undo", Plugin.UserStrings);
        Assert.Contains("Redo", Plugin.UserStrings);
        var drawHistory = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.EditControls" && target.Name == "DrawHistory").ToArray();
        Assert.Contains(new MethodName(furniture, "DrawProperties"), drawHistory);
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"), drawHistory);
        Assert.Contains(new MethodName(actors, "DrawProperties"), drawHistory);
        // Cancellation before commit: each editor's per-frame observation, then its step after the fields.
        var observe = Plugin.ReferenceCallers(target => target.Type == session && target.Name == "Observe").ToArray();
        Assert.Contains(new MethodName(furniture, "ObserveSelection"), observe);
        Assert.Contains(new MethodName(actors, "ObserveSelection"), observe);
        var step = Plugin.ReferenceCallers(target => target.Type == session && target.Name == "Step").ToArray();
        Assert.Contains(new MethodName(furniture, "StepEdit"), step);
        Assert.Contains(new MethodName(actors, "StepEdit"), step);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "IsKeyPressed"),
            caller => caller.Type == "RSyncStageCraft.Ui.EditControls" && caller.Name == "EndFields");
        // UI 3 r2: completion is the edited field's own: each field control records itself, and no UI waits on "any item active".
        var recorders = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.EditControls" && target.Name == "RecordField").ToArray();
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.ScrubControls", "Field"), recorders);
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.ScrubControls", "Bar"), recorders);
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"), recorders);
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "IsAnyItemActive"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        var begin = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.EditControls" && target.Name == "BeginFields").ToArray();
        Assert.Contains(new MethodName(furniture, "DrawProperties"), begin);
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"), begin);
        Assert.Contains(new MethodName(actors, "DrawProperties"), begin);
        // The history is observed every frame, cleared on unload, and fed only by the controllers' receipts.
        var draw = new MethodName("RSyncStageCraft.Ui.PluginUi", "Draw");
        Assert.Contains(draw, Plugin.ReferenceCallers(target => target.Type == history && target.Name == "ObserveContext"));
        Assert.Contains(draw, Plugin.ReferenceCallers(target => target.Type == history && target.Name == "Observe"));
        var clear = Plugin.ReferenceCallers(target => target.Type == history && target.Name == "Clear").ToArray();
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.PluginUi", "Dispose"), clear);
        Assert.Contains(new MethodName("RSyncStageCraft.PluginConnection", "Shutdown"), clear);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "set_Confirmed"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
        // Move to me takes each controller's apply path (one edit with a receipt), not a direct editor command.
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyTransform"),
            caller => caller.Type == furniture && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyLight"),
            caller => caller.Type == furniture && caller.Name == "DrawLightProperties");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyActor"),
            caller => caller.Type == actors && caller.Name == "DrawProperties");
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureEditor" &&
                target.Name is "NudgeAsync" or "SetLightAsync" or "SetActorTransformAsync"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        if (!DebugBuild()) return;
        const string humans = "RSyncStageCraft.Ui.HumanActorsSection";
        Assert.Contains(new MethodName(humans, "DrawProperties"), drawHistory);
        Assert.Contains(new MethodName(humans, "ObserveSelection"), observe);
        Assert.Contains(new MethodName(humans, "StepEdit"), step);
        Assert.Contains(new MethodName(humans, "DrawProperties"), begin);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "set_Confirmed"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
    }

    [Fact]
    public void ActorDeletionTakesTwoClicksInEveryOwnActorEditor()
    {
        // UI 2 item 7: the existing delete sends sit behind Confirm delete; only the owner's own editor draws it.
        const string confirmation = "RSyncStageCraft.Ui.ActorDeleteConfirmation";
        Assert.Contains("Confirm delete", Plugin.UserStrings);
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "DrawProperties");
        // UI 2 r1: the selection-change path disarms it every frame from the plugin's draw, whichever editor is drawn.
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ActorWindow" && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.PluginUi" && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "ObserveSelection");
        // UI 2 r2: the observation checks the target against this scene's desired actors (a removed target disarms).
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ActorWindow" && target.Name == "NonHumanHere"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "ObserveSelection");
        if (!DebugBuild()) return;
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.HumanActorsSection" && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.HumanActorsSection" && target.Name == "Here"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "ObserveSelection");
    }

    [Fact]
    public void SaveAndListAreAllowedWhileConnectedButTheLocalTestSpawnIsNot()
    {
        // UI 2 item 3: capture and list use the game-state checks only; the local test spawn keeps the server-session refusal.
        if (!DebugBuild()) return;
        Assert.Equal(new[] { new MethodName(Hv5RunType, "SpawnSceneExit") },
            Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "SceneExit").Distinct().ToArray());
        var capture = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "CaptureSceneExit").ToArray();
        Assert.Contains(capture, caller => caller.Type == Hv5RunType && caller.Name == "Run");
        Assert.Contains(capture, caller => caller.Type == Hv5RunType && caller.Name == "ReadOnFramework");
        Assert.Contains(Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "SpawnSceneExit"),
            caller => caller.Type == Hv5RunType && caller.Name == "Run");
    }

    [Fact]
    public void TheHumanActorsUiSendsOnlyThroughTheHv6RunAndReadsNoGameOrProvider()
    {
        if (!DebugBuild()) return;
        static bool InUi(MethodName caller) =>
            I1UiTypes.Any(type => caller.Type.StartsWith(type, StringComparison.Ordinal)) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.ActorWindow", StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.AppearanceWindow", StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.SceneHereTab", StringComparison.Ordinal);
        var calls = Plugin.CalledBy(InUi).ToArray();
        // No human create or transform is sent from the UI itself (the HV-6 run is the only sender, as before).
        Assert.DoesNotContain(calls, target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync");
        // No native, provider, baseline or capture read from the UI.
        Assert.DoesNotContain(calls, target => target.Type == Hv1NativeType || target.Type == Hv1BaselineType ||
            target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) || target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) ||
            target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal) ||
            target.Name is "ActiveProfile" or "SkeletonBoneNames" or "GetStateJson" or "StateJson" or "ReadNow" or "CaptureAsync");
        // The Actors tab's sends go through the run's three senders, and the gizmo is built only with the run's transform sender.
        Assert.Contains(calls, target => target.Type == Hv6RunType && target.Name == "PlaceLookAsync");
        Assert.Contains(calls, target => target.Type == Hv6RunType && target.Name == "DeleteHumanAsync");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == Hv6RunType && target.Name == "SendTransformAsync"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
        // The status snapshot is built from the host's own fields: no native or provider call in its builder.
        var status = Plugin.CalledBy(caller => caller.Type == Hv6RunType && caller.Name == "PublishStatus").ToArray();
        Assert.NotEmpty(status);
        Assert.DoesNotContain(status, target => target.Type == Hv1NativeType || target.Type.StartsWith(HumanPuppetNamespace + "HumanActorPenumbra", StringComparison.Ordinal) ||
            target.Type.StartsWith(HumanPuppetNamespace + "HumanActorGlamourer", StringComparison.Ordinal) ||
            target.Type.StartsWith(HumanPuppetNamespace + "HumanActorCustomizePlus", StringComparison.Ordinal) ||
            (target.Type == Hv1BaselineType && target.Name is not ("get_Phase" or "get_Stop" or "get_LiveCount")) ||
            (target.Type == HumanPuppetNamespace + "HumanCatalogueHoldSet" && target.Name is not ("get_Active" or "get_Retained")) ||
            (target.Type == HumanPuppetNamespace + "HumanCatalogueSpawnSession") || target.Name == "ReadNow");
    }

    [Fact]
    public void TheActorsPlaceIsGuardedBeforeItsCreateByTheHostsCachedState()
    {
        // I1 r1: the Actors tab's create is sent only through the guard, which refuses with the cached reason first.
        if (!DebugBuild()) return;
        const string guard = HumanPuppetNamespace + "HumanPlaceGuard";
        static bool InPlaceLook(MethodName caller) =>
            caller.Type.StartsWith(Hv6RunType + "+<PlaceLookAsync>", StringComparison.Ordinal) ||
            caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal) && caller.Name.StartsWith("<PlaceLookAsync>", StringComparison.Ordinal);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == guard && target.Name == "PlaceAsync"), InPlaceLook);
        Assert.Contains(Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_PlaceBlock"), InPlaceLook);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == guard && target.Name == "Block"),
            caller => caller.Type == Hv6RunType && caller.Name == "get_PlaceBlock");
        // The place's state machine never sends the create itself: only the lambda handed to the guard does.
        var direct = Plugin.ReferenceCallers(target => target.Name == "PlaceHumanAsync").Where(InPlaceLook).ToArray();
        Assert.NotEmpty(direct);
        Assert.All(direct, caller => Assert.True(caller.Name.StartsWith("<PlaceLookAsync>", StringComparison.Ordinal), caller.ToString()));
        // The Actors tab shows the same cached reason; it reads no host field of its own.
        Assert.Contains(Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_PlaceBlock"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.HumanActorsSection", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAppearancesHumanLooksQueueTheExistingStepsAndRefreshAfterAnUpload()
    {
        // I1 r1: Save as human look and Upload entry are the queued capture and upload steps (their own checks run again there).
        // UI 1: they live in the human-look controls, separated from the removed test panel.
        if (!DebugBuild()) return;
        const string controls = "RSyncStageCraft.Ui.HumanLookControls";
        const string window = "RSyncStageCraft.Ui.AppearanceWindow";
        Assert.Contains(Plugin.Callers(target => target.Type == controls && target.Name == "Draw"),
            caller => caller.Type == window && caller.Name == "Draw");
        var steps = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "RequestStep").ToArray();
        Assert.Contains(steps, caller => caller.Type == controls && caller.Name == "DrawSave");
        Assert.Contains(steps, caller => caller.Type == controls && caller.Name == "DrawUpload");
        // The runner publishes its status only when asked: the controls ask while they are drawn, as the removed panel did.
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.AppearanceDebugState" && target.Name == "RequestStatus"),
            caller => caller.Type == controls && caller.Name == "Draw");
        // After an upload ends, Appearances reloads its list (no other request). The ended-upload count is read
        // exactly there and in Entered (which absorbs an upload that ended while the tab was hidden), in any order.
        Assert.Equal(
            new[] { new MethodName(window, "Entered"), new MethodName(window, "RefreshAfterHumanUpload") },
            Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_UploadsEnded")
                .OrderBy(caller => caller.Type, StringComparer.Ordinal).ThenBy(caller => caller.Name, StringComparer.Ordinal).ToArray());
        Assert.Contains(Plugin.Callers(target => target.Type == window && target.Name == "Refresh"),
            caller => caller.Type == window && caller.Name == "RefreshAfterHumanUpload");
        // A6: Unpublish and Delete read the host's published snapshot only.
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanHostStatusSnapshot" && target.Name == "UsedHere"),
            caller => caller.Type == window && caller.Name == "DrawHumanLookOperations");
    }

    [Fact]
    public void UploadAndPublishRunsOnlyInItsOwnStepAndNeverPlacesUnpublishesOrDeletes()
    {
        // Upload & Publish: the combined action is the run's own step; the standalone upload step stays and never publishes.
        if (!DebugBuild()) return;
        static bool In(MethodName caller, string method) =>
            caller.Type.StartsWith(Hv6RunType + "+<" + method + ">", StringComparison.Ordinal) ||
            caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal) && caller.Name.StartsWith("<" + method + ">", StringComparison.Ordinal);
        var runs = Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanLookUploadPublish" && target.Name == "RunAsync").ToArray();
        Assert.NotEmpty(runs);
        Assert.All(runs, caller => Assert.True(In(caller, "UploadPublishAsync"), caller.ToString()));
        // Neither upload step places, moves or deletes an actor, or unpublishes or deletes a bundle.
        var forbidden = Plugin.ReferenceCallers(target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync" or "DeleteAsync" or
            "UnpublishAsync" or "DeleteBundleAsync").ToArray();
        Assert.DoesNotContain(forbidden, caller => In(caller, "UploadPublishAsync"));
        Assert.DoesNotContain(forbidden, caller => In(caller, "UploadAsync"));
        // The standalone upload's state machine still sends no publication edit.
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Name is "PublishAsync" or "RunAsync" or "UpdateBundleAsync"),
            caller => In(caller, "UploadAsync"));
    }

    [Fact]
    public void TheDebugTestPanelIsGoneAndTheHumanLookControlsAndTheirStateAreAbsentFromRelease()
    {
        // UI 1: the test panel (role selector, share and local-simulation buttons, report and event list) is removed from both builds.
        Assert.False(Plugin.HasType("RSyncStageCraft.Ui.AppearanceDebugPanel"));
        Assert.False(Plugin.HasField("RSyncStageCraft.Ui.AppearanceWindow", "humanDebug"));
        foreach (var text in new[] { "Human appearance test (Debug)", "Copy test report", "Receiver (B)", "Owner (A)", "Share entry", "Place shared actor",
                     "Unshare entry", "Spawn saved look locally", "Spawn at test scale", "Recent test events", "Local simulation (disconnected)" })
            Assert.False(Plugin.UserStrings.Contains(text), text);
        foreach (var type in new[] { "HumanLookControls", "AppearanceDebugState", "AppearanceDebugSnapshot", "AppearanceDebugEntry", "AppearanceDebugLine" })
            Assert.Equal(Debug, Plugin.HasType("RSyncStageCraft.Ui." + type));
        Assert.Equal(Debug, Plugin.HasField("RSyncStageCraft.Ui.AppearanceWindow", "humanLooks"));
        Assert.Equal(Debug, Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanAppearanceDebug"));
        // The runner's state keeps its report text (no UI offers it any more).
        Assert.Equal(Debug, Plugin.UserStrings.Contains("RSC human appearance test (Debug)\n"));
    }

    [Fact]
    public void AppearanceButtonsUseTheConsoleQueueAndNeverCallProvidersOrNativeSpawns()
    {
        if (!DebugBuild()) return;
        const string panel = "RSyncStageCraft.Ui.HumanLookControls";
        var callers = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "RequestStep").ToArray();
        Assert.Contains(callers, caller => caller.Type == Hv5RunType && caller.Name == "OnCommand");
        Assert.Contains(callers, caller => caller.Type == panel);
        Assert.All(callers, caller => Assert.True(caller.Type == panel || caller.Type == Hv5RunType && caller.Name == "OnCommand"));
        Assert.Contains(Plugin.Callers(target => target.Type == panel && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.AppearanceWindow" && caller.Name == "Draw");
        var calls = Plugin.CalledBy(caller => caller.Type == panel).ToArray();
        Assert.DoesNotContain(calls, target => target.Type == Hv1NativeType || target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal) ||
            target.Name is "CaptureAsync" or "PlaceHumanAsync" or "SetHumanTransformAsync" or "DeleteAsync" or
                "ActiveProfile" or "SkeletonBoneNames" or "GetStateJson" or "StateJson" or "ReadNow");
    }

    [Theory]
    [InlineData("CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter")]
    [InlineData("CustomizePlus.Profile.AddPlayerCharacter")]
    [InlineData("CustomizePlus.Profile.RemovePlayerCharacter")]
    [InlineData("CustomizePlus.Profile.EnableByUniqueId")]
    [InlineData("CustomizePlus.Profile.DisableByUniqueId")]
    [InlineData("CustomizePlus.Profile.SetPriorityByUniqueId")]
    [InlineData("CustomizePlus.Profile.EnableTemplateByUniqueId")]
    [InlineData("CustomizePlus.Profile.DisableTemplateByUniqueId")]
    [InlineData("CustomizePlus.Profile.OnUpdate")]
    public void NoBuildHoldsACustomizePlusDeletionByIndexOrPersistentProfileLabel(string label) =>
        // Owner decision D4: no deletion by object index; and no persistent profile, character, priority or template write,
        // and no Customize+ event, in either build.
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith(label, StringComparison.Ordinal));

    [Theory]
    [InlineData("Debug tools")]
    [InlineData("self-test")]
    [InlineData("spike")]
    [InlineData("Play for verification")]
    [InlineData("Observation run: ")]
    public void NoDevelopmentUiTextExists(string text) =>
        Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(text, StringComparison.OrdinalIgnoreCase));

    private readonly record struct MethodName(string Type, string Name);

    /// <summary>The plugin assembly read as metadata and IL; nothing is loaded or run.</summary>
    private sealed class PluginMetadata
    {
        private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(code => code.Value);

        private readonly List<(MethodName Method, MethodName[] Calls)> bodies = [];
        private readonly List<(MethodName Method, MethodName[] Calls)> referenceBodies = [];
        private readonly HashSet<string> types = new(StringComparer.Ordinal);
        private readonly HashSet<MethodName> methods = [];
        private readonly Dictionary<MethodName, string> fields = [];

        public PluginMetadata(string path)
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var strings = new List<string>();
            var handle = MetadataTokens.UserStringHandle(1);
            while (!handle.IsNil)
            {
                strings.Add(reader.GetUserString(handle));
                handle = reader.GetNextHandle(handle);
            }
            UserStrings = strings;
            ReferencedTypeNames = reader.TypeReferences
                .Select(reference => reader.GetTypeReference(reference))
                .Select(reference => reader.GetString(reference.Namespace) + "." + reader.GetString(reference.Name))
                .ToHashSet(StringComparer.Ordinal);
            var provider = new TypeNameProvider();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                var typeName = TypeName(reader, typeHandle);
                types.Add(typeName);
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    fields[new(typeName, reader.GetString(field.Name))] = field.DecodeSignature(provider, null);
                }
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    var name = new MethodName(typeName, reader.GetString(method.Name));
                    methods.Add(name);
                    if (method.RelativeVirtualAddress != 0)
                    {
                        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
                        bodies.Add((name, Calls(reader, il, Resolve)));
                        referenceBodies.Add((name, Calls(reader, il, ResolveWithReferences)));
                    }
                }
            }
        }

        public IReadOnlyList<string> UserStrings { get; }

        /// <summary>Every type another assembly defines that the plugin names, as namespace and name.</summary>
        public IReadOnlyCollection<string> ReferencedTypeNames { get; }
        public IReadOnlyCollection<string> TypeNames => types;

        public bool HasType(string name) => types.Contains(name);
        public bool HasMethod(string type, string name) => methods.Contains(new(type, name));
        public bool HasField(string type, string name) => fields.ContainsKey(new(type, name));

        public IReadOnlyList<string> FieldsOfType(string type, string fieldType) =>
            fields.Where(entry => entry.Key.Type == type && entry.Value == fieldType).Select(entry => entry.Key.Name).ToArray();

        /// <summary>Methods whose IL calls, constructs or takes the address of a matching method.</summary>
        public IEnumerable<MethodName> Callers(Func<MethodName, bool> target) =>
            bodies.Where(body => body.Calls.Any(target)).Select(body => body.Method).Distinct();

        /// <summary>Every method (resolved as <see cref="ReferenceCallers"/> resolves it) that a matching method's IL calls.</summary>
        public IEnumerable<MethodName> CalledBy(Func<MethodName, bool> caller) =>
            referenceBodies.Where(body => caller(body.Method)).SelectMany(body => body.Calls);

        /// <summary>
        /// As <see cref="Callers"/>, but a call into another assembly (a member
        /// reference whose parent is a type reference) is also resolved, by
        /// namespace and name.
        /// </summary>
        public IEnumerable<MethodName> ReferenceCallers(Func<MethodName, bool> target) =>
            referenceBodies.Where(body => body.Calls.Any(target)).Select(body => body.Method).Distinct();

        private static MethodName[] Calls(MetadataReader reader, byte[] il, Func<MetadataReader, EntityHandle, MethodName?> resolve)
        {
            var calls = new List<MethodName>();
            var offset = 0;
            while (offset < il.Length)
            {
                short value = il[offset++];
                if (value == 0xFE)
                    value = unchecked((short)(0xFE00 | il[offset++]));
                var code = OpCodesByValue[value];
                switch (code.OperandType)
                {
                    case OperandType.InlineMethod:
                        var token = BitConverter.ToInt32(il, offset);
                        if (resolve(reader, MetadataTokens.EntityHandle(token)) is { } called)
                            calls.Add(called);
                        offset += 4;
                        break;
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        offset += 1;
                        break;
                    case OperandType.InlineVar:
                        offset += 2;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        var count = BitConverter.ToInt32(il, offset);
                        offset += 4 + 4 * count;
                        break;
                    default:
                        offset += 4;
                        break;
                }
            }
            return calls.ToArray();
        }

        private static MethodName? Resolve(MetadataReader reader, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return new(TypeName(reader, method.GetDeclaringType()), reader.GetString(method.Name));
                case HandleKind.MethodSpecification:
                    return Resolve(reader, reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
                case HandleKind.MemberReference:
                    var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                    return member.Parent.Kind == HandleKind.TypeDefinition
                        ? new(TypeName(reader, (TypeDefinitionHandle)member.Parent), reader.GetString(member.Name))
                        : null;
                default:
                    return null;
            }
        }

        private static MethodName? ResolveWithReferences(MetadataReader reader, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodSpecification:
                    return ResolveWithReferences(reader, reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
                case HandleKind.MemberReference:
                    var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                    return member.Parent.Kind == HandleKind.TypeReference
                        ? new(TypeName(reader, (TypeReferenceHandle)member.Parent), reader.GetString(member.Name))
                        : Resolve(reader, handle);
                default:
                    return Resolve(reader, handle);
            }
        }

        private static string TypeName(MetadataReader reader, TypeReferenceHandle handle)
        {
            var type = reader.GetTypeReference(handle);
            var name = reader.GetString(type.Name);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? TypeName(reader, (TypeReferenceHandle)type.ResolutionScope) + "+" + name
                : (type.Namespace.IsNil ? "" : reader.GetString(type.Namespace) + ".") + name;
        }

        private static string TypeName(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var declaring = type.GetDeclaringType();
            return declaring.IsNil
                ? (type.Namespace.IsNil ? "" : reader.GetString(type.Namespace) + ".") + name
                : TypeName(reader, declaring) + "+" + name;
        }

        /// <summary>Type names from field signatures, without resolving any assembly.</summary>
        private sealed class TypeNameProvider : ISignatureTypeProvider<string, object?>
        {
            public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[*]";
            public string GetByReferenceType(string elementType) => elementType + "&";
            public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
            public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) =>
                genericType + "<" + string.Join(",", typeArguments) + ">";
            public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
            public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
            public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
            public string GetPinnedType(string elementType) => elementType;
            public string GetPointerType(string elementType) => elementType + "*";
            public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
            public string GetSZArrayType(string elementType) => elementType + "[]";
            public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
                TypeName(reader, handle);
            public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            {
                var type = reader.GetTypeReference(handle);
                return reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
            }
            public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle,
                byte rawTypeKind) => "spec";
        }
    }
}
