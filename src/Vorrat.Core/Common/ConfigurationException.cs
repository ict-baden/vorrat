// SPDX-License-Identifier: MIT
namespace Vorrat.Core.Data;

/// <summary>Falsche oder unvollständige Konfiguration; die Meldung ist für den Betreiber bestimmt.</summary>
public sealed class ConfigurationException(string message) : Exception(message);
