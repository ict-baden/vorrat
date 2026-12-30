// SPDX-License-Identifier: MIT
using System.Collections.Frozen;

namespace Vorrat.Upstream.Metadata;

/// <summary>
/// Die fest vergebenen Kennungen der Klassifikationen. Ein Update nennt seine Klassifikation und seine Produkte auf dieselbe Weise; erst diese
/// Liste trennt sie, ohne dass der Katalog schon vorliegen muss.
/// </summary>
public static class KnownClassifications
{
    /// <summary>Wichtige Updates.</summary>
    public static readonly Guid CriticalUpdates = new("e6cf1350-c01b-414d-a61f-263d14d133b4");

    /// <summary>Definitionsupdates, zum Beispiel für den Virenschutz.</summary>
    public static readonly Guid DefinitionUpdates = new("e0789628-ce08-4437-be74-2495b842f43b");

    /// <summary>Treiber.</summary>
    public static readonly Guid Drivers = new("ebfc1fc5-71a4-4f7b-9aca-3b9a503104a0");

    /// <summary>Feature Packs.</summary>
    public static readonly Guid FeaturePacks = new("b54e7d24-7add-428f-8b75-90a396fa584f");

    /// <summary>Sicherheitsupdates.</summary>
    public static readonly Guid SecurityUpdates = new("0fa1201d-4330-4fa8-8ae9-b877473b6441");

    /// <summary>Service Packs.</summary>
    public static readonly Guid ServicePacks = new("68c5b0a3-d1a6-4553-ae49-01d3a7827828");

    /// <summary>Tools.</summary>
    public static readonly Guid Tools = new("b4832bd8-e735-4761-8daf-37f882276dab");

    /// <summary>Update-Rollups.</summary>
    public static readonly Guid UpdateRollups = new("28bc880e-0592-4cbf-8f95-c79b17911d5f");

    /// <summary>Updates.</summary>
    public static readonly Guid Updates = new("cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83");

    /// <summary>Upgrades: neue Fassungen des Betriebssystems.</summary>
    public static readonly Guid Upgrades = new("3689bdc8-b205-4af4-8d4a-a63924c5e9d5");

    /// <summary>Alle.</summary>
    public static IReadOnlySet<Guid> All { get; } = new[]
    {
        CriticalUpdates, DefinitionUpdates, Drivers, FeaturePacks, SecurityUpdates, ServicePacks, Tools, UpdateRollups, Updates, Upgrades,
    }.ToFrozenSet();
}
