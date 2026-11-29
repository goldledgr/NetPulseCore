using System.Collections.Frozen;

namespace NetPulse.Core.Catalog;

/// <summary>The v1 optimization catalog (PRD §3.3.1).</summary>
public static class OptimizationCatalog
{
    private static readonly FrozenSet<string> Binary = new[] { "0", "1" }.ToFrozenSet(StringComparer.Ordinal);

    public static IReadOnlyList<CatalogEntryDefinition> Entries { get; } =
    [
        new()
        {
            Id = "adapter.power.allowTurnOff",
            Title = "Stop Windows turning the adapter off to save power",
            Explanation = "Windows can power down the network adapter when it thinks it's idle. Waking it back up can cause short dropouts and lag spikes, especially on Wi-Fi.",
            Mechanism = "MSFT_NetAdapterPowerManagementSettingData.AllowComputerToTurnOffDevice",
            TradeOffs = "Slightly higher power use. On laptops, NetPulse applies this only while plugged in.",
            Grade = EvidenceGrade.Proven,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Wifi | AdapterKind.Ethernet,
            Target = TargetKind.AdapterPowerManagement,
            Keyword = "AllowComputerToTurnOffDevice",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "10 min router latency p99 and disconnect count, before vs. after.",
            AllowedValues = new[] { "Enabled", "Disabled" }.ToFrozenSet(StringComparer.Ordinal),
            AcPowerOnly = true,
        },
        new()
        {
            Id = "power.wireless.mode",
            Title = "Wireless adapter power plan: Maximum Performance (plugged in)",
            Explanation = "The Windows power plan has a separate power-saving level for Wi-Fi. Maximum Performance keeps the radio fully awake.",
            Mechanism = "Power scheme subgroup 19cbb8fa-5279-450e-9fac-8a3d5fedd0c1, setting 12bbebe6-58d6-4636-95bb-3217ef867c1a, via PowerWriteACValueIndex",
            TradeOffs = "Only changes the plugged-in (AC) value, so battery life isn't affected.",
            Grade = EvidenceGrade.Proven,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Wifi,
            Target = TargetKind.PowerSchemeSetting,
            Keyword = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1/12bbebe6-58d6-4636-95bb-3217ef867c1a",
            MeasurementPlan = "10 min router latency p99 and disconnect count, before vs. after.",
            AllowedRange = new NumericRange(0, 3), // 0 = Maximum Performance … 3 = Maximum Power Saving
            AcPowerOnly = true,
        },
        new()
        {
            Id = "adapter.interruptModeration",
            Title = "Interrupt Moderation",
            Explanation = "The adapter groups incoming packets before telling the CPU about them. Turning it off can lower latency slightly.",
            Mechanism = "MSFT_NetAdapterAdvancedPropertySettingData, keyword *InterruptModeration",
            TradeOffs = "Higher CPU use and possibly lower maximum throughput. Measured on your PC before it's kept.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Moderate,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Ethernet | AdapterKind.Wifi,
            Target = TargetKind.AdapterAdvancedProperty,
            Keyword = "*InterruptModeration",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "Idle and loaded jitter, CPU %, and throughput, before vs. after.",
            AllowedValues = Binary,
        },
        new()
        {
            Id = "adapter.eee",
            Title = "Energy Efficient Ethernet",
            Explanation = "Lets the Ethernet link drop into low-power states between packets. Waking up adds small delays.",
            Mechanism = "MSFT_NetAdapterAdvancedPropertySettingData, keyword *EEE (vendor keywords discovered at runtime)",
            TradeOffs = "Slightly higher power use when idle.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Ethernet,
            Target = TargetKind.AdapterAdvancedProperty,
            Keyword = "*EEE",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "Router latency p99, before vs. after.",
            AllowedValues = Binary,
        },
        new()
        {
            Id = "adapter.flowControl",
            Title = "Flow Control",
            Explanation = "Lets the adapter and switch pause each other when buffers fill. It can prevent loss, or add delay, depending on the network.",
            Mechanism = "MSFT_NetAdapterAdvancedPropertySettingData, keyword *FlowControl",
            TradeOffs = "Turning it off can cause packet loss on congested links. Measured before it's kept.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Moderate,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Ethernet,
            Target = TargetKind.AdapterAdvancedProperty,
            Keyword = "*FlowControl",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "Throughput and loss under load, before vs. after.",
        },
        new()
        {
            Id = "adapter.rss",
            Title = "Receive Side Scaling",
            Explanation = "Spreads incoming network processing across several CPU cores. It's usually already on; NetPulse checks it.",
            Mechanism = "MSFT_NetAdapterRssSettingData.Enabled",
            TradeOffs = "Rarely any downside when supported.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Ethernet,
            Target = TargetKind.AdapterRss,
            Keyword = "Enabled",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "Per-core CPU distribution under load, before vs. after.",
            AllowedValues = new[] { "True", "False" }.ToFrozenSet(StringComparer.Ordinal),
        },
        new()
        {
            Id = "wifi.roamAggressiveness",
            Title = "Roaming aggressiveness",
            Explanation = "How eagerly the Wi-Fi adapter looks for a better access point. Scanning can cause brief lag spikes on a desktop that never moves.",
            Mechanism = "MSFT_NetAdapterAdvancedPropertySettingData, keyword *RoamAggressiveness (or vendor keyword)",
            TradeOffs = "Lower values suit desktops; laptops that move between rooms may hold onto a weak signal for longer.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Wifi,
            Target = TargetKind.AdapterAdvancedProperty,
            Keyword = "*RoamAggressiveness",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "Roam and disconnect event count (WLAN notifications), before vs. after.",
        },
        new()
        {
            Id = "wifi.preferredBand",
            Title = "Prefer 5 GHz / 6 GHz",
            Explanation = "Asks the adapter to choose the faster, less crowded bands when your router offers them.",
            Mechanism = "Vendor advanced property (e.g. *PreferredBand, RoamingPreferredBandType), discovered at runtime",
            TradeOffs = "5/6 GHz has shorter range; through several walls 2.4 GHz may be more stable.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Wifi,
            Target = TargetKind.AdapterAdvancedProperty,
            Keyword = "*PreferredBand",
            Restart = RestartRequirement.AdapterRestart,
            MeasurementPlan = "Band, link rate, and router latency, before vs. after.",
        },
        new()
        {
            Id = "tcp.autotuning",
            Title = "TCP receive auto-tuning",
            Explanation = "Lets Windows grow the TCP receive window for fast downloads. It should be 'Normal'. 'Disabled' or 'Highly Restricted' (often left by old tweak tools) can badly slow downloads.",
            Mechanism = "MSFT_NetTCPSetting.AutoTuningLevelLocal",
            TradeOffs = "None at Normal. NetPulse only reports this; it recommends resetting to Normal.",
            Grade = EvidenceGrade.Proven,
            Risk = RiskLevel.Moderate,
            Mode = EntryMode.CheckOnly,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.TcpSetting,
            Keyword = "AutoTuningLevelLocal",
            MeasurementPlan = "Single-stream download throughput.",
        },
        new()
        {
            Id = "tcp.ecn",
            Title = "Explicit Congestion Notification",
            Explanation = "Lets routers signal congestion without dropping packets, when both ends support it.",
            Mechanism = "MSFT_NetTCPSetting.EcnCapability",
            TradeOffs = "A few old network devices mishandle ECN. Measured before it's kept.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.TcpSetting,
            Keyword = "EcnCapability",
            MeasurementPlan = "Latency under load, before vs. after.",
            AllowedValues = new[] { "Enabled", "Disabled" }.ToFrozenSet(StringComparer.Ordinal),
        },
        new()
        {
            Id = "os.networkThrottlingIndex",
            Title = "Multimedia network throttling",
            Explanation = "Limits non-media network processing while audio or video plays. Widely recommended by tweak guides, but it has little measurable effect on current Windows.",
            Mechanism = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex",
            TradeOffs = "Off by default and never part of a preset. Included so you can see the real value.",
            Grade = EvidenceGrade.LegacyMinimal,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.RegistryValue,
            Keyword = "NetworkThrottlingIndex",
            Restart = RestartRequirement.Reboot,
            MeasurementPlan = "Router latency during media playback, before vs. after.",
            // 10 = Windows default; 4294967295 (0xFFFFFFFF) = throttling off.
            AllowedValues = new[] { "10", "4294967295" }.ToFrozenSet(StringComparer.Ordinal),
        },
        new()
        {
            Id = "ip.mtu",
            Title = "Interface MTU",
            Explanation = "The largest packet your connection carries. NetPulse measures the real path MTU and only suggests a change if your setting is too big for the path.",
            Mechanism = "MSFT_NetIPInterface.NlMtu, after a Don't-Fragment ICMP binary search",
            TradeOffs = "A too-small MTU wastes bandwidth; a too-large one causes fragmentation or stalls.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Moderate,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Wifi | AdapterKind.Ethernet,
            Target = TargetKind.IpInterface,
            Keyword = "NlMtu",
            MeasurementPlan = "Path MTU re-test plus a large-transfer success check.",
            AllowedRange = new NumericRange(1280, 9000),
        },
        new()
        {
            Id = "ipv6.transition",
            Title = "IPv6 transition technologies (Teredo / 6to4 / ISATAP)",
            Explanation = "Older tunnels that carry IPv6 over IPv4. NetPulse reports their state. Native IPv6 is never disabled, and disabling Teredo breaks Xbox party chat and some peer-to-peer games.",
            Mechanism = "MSFT_NetTeredoConfiguration, MSFT_Net6to4Configuration, MSFT_NetISATAPConfiguration",
            TradeOffs = "Report only.",
            Grade = EvidenceGrade.LegacyMinimal,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.CheckOnly,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.TransitionTechnology,
            MeasurementPlan = "None (report only).",
        },
        new()
        {
            Id = "dns.servers",
            Title = "DNS servers",
            Explanation = "The servers that turn website names into addresses. A faster, reliable resolver makes pages and game logins start sooner; it doesn't change download speed.",
            Mechanism = "SetInterfaceDnsSettings (iphlpapi) NameServer for the adapter; 'automatic' = use the servers your router provides (DHCP)",
            TradeOffs = "Public resolvers can't see names on your local network or ISP-only services. Only change after a benchmark shows a clear gain.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.Wifi | AdapterKind.Ethernet,
            Target = TargetKind.DnsServers,
            Keyword = "DnsServers",
            MeasurementPlan = "DNS benchmark: median and p95 lookup time before vs. after.",
        },
        new()
        {
            Id = "debloat.deliveryOptimization",
            Title = "Delivery Optimization sharing",
            Explanation = "Windows can upload update files to other PCs on the internet. Uploads compete with games and calls for your connection's upload capacity.",
            Mechanism = @"HKU\S-1-5-20\Software\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Settings\DownloadMode (the value the Settings app writes): 0 = off, 1 = PCs on my local network, 3 = PCs on the internet",
            TradeOffs = "Windows Update still works with any value; it just downloads from Microsoft instead of peers.",
            Grade = EvidenceGrade.Proven,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.RegistryValue,
            Keyword = "DownloadMode",
            MeasurementPlan = "Upload throughput and latency under load while Windows Update is active.",
            AllowedValues = new[] { "0", "1", "3" }.ToFrozenSet(StringComparer.Ordinal),
        },
        new()
        {
            Id = "tcp.nagle",
            Title = "Nagle's algorithm / delayed ACK",
            Explanation = "Tweak guides often suggest TcpAckFrequency and TCPNoDelay. Current Windows ignores TCPNoDelay in the registry (apps set it per connection), and most competitive games use UDP, which these don't affect.",
            Mechanism = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid}\TcpAckFrequency, TCPNoDelay",
            TradeOffs = "Explanation only; NetPulse doesn't change these.",
            Grade = EvidenceGrade.LegacyMinimal,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.EducationOnly,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.RegistryValue,
            MeasurementPlan = "None (education only).",
        },
        new()
        {
            Id = "gaming.dscp",
            Title = "Mark game traffic as high priority (DSCP 46)",
            Explanation = "Windows tags every packet your game sends with the Expedited Forwarding priority mark. Routers with QoS / SQM that honour DSCP send those packets first when the upload is busy.",
            Mechanism = @"MSFT_NetQosPolicySettingData (root\StandardCimv2), one policy per program named 'NetPulse Gaming - <program>', AppPathNameMatchCondition = program, DSCPAction = 46",
            TradeOffs = "Has no effect unless your router (or ISP) honours DSCP marks; many home routers ignore them. Some ISPs clear the marks.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.QosDscpPolicy,
            Keyword = "NetPulse Gaming - ",
            MeasurementPlan = "Game-port latency under upload load (bufferbloat test) with and without the marks.",
        },
        ..UpdaterServices(),
    ];

    /// <summary>Start types a service-start-type entry can hold.</summary>
    public static FrozenSet<string> ServiceStartTypes { get; } =
        new[] { "Automatic", "AutomaticDelayed", "Manual", "Disabled" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Well-known third-party auto-updaters (PRD DBL-3). Only "Manual" can be proposed (restores may use any of <see cref="ServiceStartTypes"/>): the app's own
    /// update check can still start the service, so updates keep working. Microsoft and VPN services
    /// are never listed, and the worker refuses any service whose binary lives under Windows.
    /// </summary>
    private static IEnumerable<CatalogEntryDefinition> UpdaterServices() =>
        new (string Id, string Name, string Service)[]
        {
            ("google", "Google Updater", "GoogleUpdaterService*"),
            ("googleInternal", "Google Updater (internal)", "GoogleUpdaterInternalService*"),
            ("googleLegacy", "Google Update (legacy)", "gupdate"),
            ("brave", "Brave Update", "brave"),
            ("asus", "ASUS Update", "asus"),
            ("lghub", "Logitech G HUB Updater", "LGHUBUpdaterService"),
            ("adobe", "Adobe Acrobat Update", "AdobeARMservice"),
            ("mozilla", "Mozilla Maintenance", "MozillaMaintenance"),
            ("dropbox", "Dropbox Update", "dbupdate"),
        }.Select(u => new CatalogEntryDefinition
        {
            Id = $"service.updater.{u.Id}",
            Title = $"{u.Name}: start only when needed",
            Explanation = $"{u.Name} is set to start with Windows. Switching it to Manual stops it running at every boot; the app can still start it to check for updates.",
            Mechanism = $"Service start type of '{u.Service}' via ChangeServiceConfigW",
            TradeOffs = "Updates may arrive a little later. A running updater keeps running until it exits or the PC restarts.",
            Grade = EvidenceGrade.Situational,
            Risk = RiskLevel.Safe,
            Mode = EntryMode.Writable,
            AppliesTo = AdapterKind.System,
            Target = TargetKind.ServiceStartType,
            Keyword = u.Service,
            MeasurementPlan = "Boot-time background connections from the updater, before vs. after.",
            // Built inline: this runs during the Entries initializer, before later static fields exist.
            AllowedValues = new[] { "Manual" }.ToFrozenSet(StringComparer.Ordinal),
        });

    private static readonly FrozenDictionary<string, CatalogEntryDefinition> ById =
        Entries.ToFrozenDictionary(e => e.Id, StringComparer.Ordinal);

    public static CatalogEntryDefinition? Find(string id) => ById.GetValueOrDefault(id);
}
