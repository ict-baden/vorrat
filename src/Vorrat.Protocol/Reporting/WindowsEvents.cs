// SPDX-License-Identifier: MIT
using System.Collections.Frozen;

namespace Vorrat.Protocol;

/// <summary>Gruppe eines Ereignisses, wie in der Tabelle der Spezifikation.</summary>
public enum WindowsEventKind
{
    /// <summary>Suche nach Updates.</summary>
    Detection,

    /// <summary>Zustand aller Updates eines Rechners oder seines Update-Dienstes.</summary>
    Status,

    /// <summary>Herunterladen.</summary>
    Download,

    /// <summary>Installieren oder Entfernen.</summary>
    Install,

    /// <summary>Abschluss eines vorbereiteten Updates.</summary>
    Commit,

    /// <summary>Zurücknehmen.</summary>
    Revert,

    /// <summary>Ausblenden und Einblenden durch einen Benutzer.</summary>
    Visibility,

    /// <summary>Sonstiges, z. B. der Neustart.</summary>
    Misc,
}

/// <summary>Zustand eines Updates auf einem Rechner.</summary>
public enum UpdateState
{
    /// <summary>Nicht gemeldet.</summary>
    Unknown,

    /// <summary>Passt nicht zu diesem Rechner.</summary>
    NotApplicable,

    /// <summary>Wird benötigt.</summary>
    Needed,

    /// <summary>Heruntergeladen, noch nicht installiert.</summary>
    Downloaded,

    /// <summary>Installiert, wirksam nach dem Neustart.</summary>
    InstalledPendingRestart,

    /// <summary>Installiert.</summary>
    Installed,

    /// <summary>Herunterladen, Installieren oder Entfernen fehlgeschlagen.</summary>
    Failed,
}

/// <summary>Eintrag der Ereignistabelle.</summary>
/// <param name="Id">Nummer.</param>
/// <param name="Name">Name in der Spezifikation.</param>
/// <param name="Kind">Gruppe.</param>
/// <param name="Meaning">Bedeutung in einem kurzen englischen Satz, für Protokolle.</param>
/// <param name="State">Zustand, den das Ereignis für das genannte Update belegt; <c>null</c>, wenn es keinen eindeutigen belegt.</param>
/// <param name="Deprecated">In der Spezifikation als veraltet gekennzeichnet. Windows 11 meldet 156 trotzdem.</param>
public sealed record WindowsEvent(int Id, string Name, WindowsEventKind Kind, string Meaning, UpdateState? State = null, bool Deprecated = false);

/// <summary>
/// Die Ereignisse aus der „EventID Table“ in MS-WUSP 2.2.2.3.1. Die Zuordnung zu einem Zustand ist unsere Auswertung der dortigen Beschreibung.
/// Nach dem Entfernen oder Zurücknehmen gilt der Zustand als unbekannt, bis der Rechner wieder gesucht hat.
/// </summary>
public static class WindowsEvents
{
    /// <summary>Suche erfolgreich.</summary>
    public const int DetectionFinished = 147;

    /// <summary>Suche fehlgeschlagen.</summary>
    public const int DetectionFailed = 148;

    /// <summary>Zustand aller Updates, ältere Form.</summary>
    public const int Status = 153;

    /// <summary>Zustand aller Updates.</summary>
    public const int Status30 = 156;

    /// <summary>Neustart nach einer Installation abgeschlossen.</summary>
    public const int RebootCompleted = 202;

    /// <summary>Alle Ereignisse der Tabelle nach Nummer.</summary>
    public static FrozenDictionary<int, WindowsEvent> All { get; } = Table().ToFrozenDictionary(e => e.Id);

    /// <summary>Ereignis zu einer Nummer; <c>null</c>, wenn die Spezifikation sie nicht nennt.</summary>
    /// <param name="id">Nummer.</param>
    public static WindowsEvent? Find(int id) => All.GetValueOrDefault(id);

    private static WindowsEvent[] Table() =>
    [
        new(141, "AGENT_DETECTION_STARTED", WindowsEventKind.Detection, "Check for updates started."),
        new(145, "AGENT_DETECTION_RETRY", WindowsEventKind.Detection, "Check for updates is being repeated."),
        new(146, "AGENT_DETECTION_CANCELED", WindowsEventKind.Detection, "Check for updates was canceled."),
        new(147, "AGENT_DETECTION_FINISHED", WindowsEventKind.Detection, "Check for updates succeeded."),
        new(148, "AGENT_DETECTION_FAILED", WindowsEventKind.Detection, "Check for updates failed."),
        new(150, "AGENT_DETECTION_QOS", WindowsEventKind.Detection, "Duration and other measurements of a check for updates."),
        new(157, "AGENT_DETECTION_INIT_FAILED", WindowsEventKind.Detection, "Check for updates could not be started."),
        new(158, "AGENT_DETECTION_SERVICE_REG_FAILED", WindowsEventKind.Detection, "The update service could not be registered on the computer."),

        new(149, "AU_UNABLE_TO_CONNECT", WindowsEventKind.Status, "The computer could not connect to the update service.", Deprecated: true),
        new(153, "AGENT_STATUS", WindowsEventKind.Status, "State of all updates, older form.", Deprecated: true),
        new(154, "AGENT_INVALID_PID", WindowsEventKind.Status, "The computer has an invalid product ID.", Deprecated: true),
        new(156, "AGENT_STATUS_30", WindowsEventKind.Status, "State of all updates.", Deprecated: true),

        new(161, "AGENT_DOWNLOAD_FAILED", WindowsEventKind.Download, "Download failed.", UpdateState.Failed),
        new(162, "AGENT_DOWNLOAD_SUCCEEDED", WindowsEventKind.Download, "Download succeeded.", UpdateState.Downloaded),
        new(163, "AGENT_DOWNLOAD_CANCELED", WindowsEventKind.Download, "Download was canceled."),
        new(164, "AGENT_DOWNLOAD_SUCCEEDED_FROM_PEER", WindowsEventKind.Download, "Download succeeded, partly from another computer.", UpdateState.Downloaded),
        new(165, "AGENT_DOWNLOAD_SUSPENDED", WindowsEventKind.Download, "Download paused."),
        new(166, "AGENT_DOWNLOAD_RESUMED", WindowsEventKind.Download, "Download resumed."),
        new(167, "AGENT_DOWNLOAD_STARTED", WindowsEventKind.Download, "Download started."),
        new(168, "AGENT_DOWNLOAD_QUEUED", WindowsEventKind.Download, "Download is waiting."),
        new(169, "AGENT_DOWNLOAD_HEARTBEAT", WindowsEventKind.Download, "Download is still running."),
        new(170, "AGENT_DOWNLOAD_PROGRESS", WindowsEventKind.Download, "Download progress."),

        new(181, "AGENT_INSTALLING_STARTED", WindowsEventKind.Install, "Installation started."),
        new(182, "AGENT_INSTALLING_FAILED", WindowsEventKind.Install, "Installation failed.", UpdateState.Failed),
        new(183, "AGENT_INSTALLING_SUCCEEDED", WindowsEventKind.Install, "Installation succeeded.", UpdateState.Installed),
        new(184, "AGENT_INSTALL_COMPLETE_WITH_REBOOT", WindowsEventKind.Install, "Installation succeeded, restart required.", UpdateState.InstalledPendingRestart),
        new(186, "AGENT_INSTALL_CANCEL", WindowsEventKind.Install, "Installation was canceled by the user."),
        new(187, "AGENT_INSTALL_KILLED", WindowsEventKind.Install, "Installation took too long and was stopped.", UpdateState.Failed),
        new(188, "AU_SCHEDULED_INSTALL_READY", WindowsEventKind.Install, "Updates are downloaded and scheduled for installation.", Deprecated: true),
        new(189, "AU_UNSCHEDULED_INSTALL_READY", WindowsEventKind.Install, "Updates are downloaded and ready for installation.", Deprecated: true),
        new(190, "AU_SCHEDULED_INSTALL_SUCCESS", WindowsEventKind.Install, "Scheduled installation succeeded.", UpdateState.Installed),
        new(191, "AU_SCHEDULED_INSTALL_COMPLETE_WITH_REBOOT", WindowsEventKind.Install, "Scheduled installation succeeded, restart required.", UpdateState.InstalledPendingRestart),
        new(192, "AU_SCHEDULED_INSTALL_KILLED", WindowsEventKind.Install, "Scheduled installation took too long and was stopped.", UpdateState.Failed),
        new(193, "AU_UNSCHEDULED_REBOOT_REQUIRED", WindowsEventKind.Install, "Restart required.", Deprecated: true),
        new(194, "AU_SCHEDULED_REBOOT_REQUIRED", WindowsEventKind.Install, "Restart is scheduled.", Deprecated: true),
        new(195, "AU_SCHEDULED_INSTALL_FAILED", WindowsEventKind.Install, "Scheduled installation failed.", UpdateState.Failed),
        new(197, "AU_SHUTDOWN_INSTALL_SUCCESS", WindowsEventKind.Install, "Installation at shutdown succeeded.", UpdateState.Installed),
        new(198, "AU_SHUTDOWN_INSTALL_FAILED", WindowsEventKind.Install, "Installation at shutdown failed.", UpdateState.Failed),
        new(199, "AU_SHUTDOWN_INSTALL_COMPLETE_WITH_REBOOT", WindowsEventKind.Install, "Installation at shutdown succeeded, restart required.", UpdateState.InstalledPendingRestart),
        new(200, "AU_SHUTDOWN_INSTALL_KILLED", WindowsEventKind.Install, "Installation at shutdown took too long and was stopped.", UpdateState.Failed),
        new(203, "AGENT_INSTALLING_FAILED_POST_REBOOT", WindowsEventKind.Install, "Installation failed after the restart.", UpdateState.Failed),
        new(204, "AGENT_INSTALLING_FAILED_POST_REBOOT", WindowsEventKind.Install, "Installation failed after the restart.", UpdateState.Failed, Deprecated: true),
        new(221, "AGENT_UNINSTALLING_FAILED", WindowsEventKind.Install, "Removal failed.", UpdateState.Failed),
        new(222, "AGENT_UNINSTALLING_SUCCEEDED", WindowsEventKind.Install, "Removal succeeded.", UpdateState.Unknown),
        new(223, "AGENT_UNINSTALL_CANCEL", WindowsEventKind.Install, "Removal was canceled by the user."),
        new(224, "AGENT_UNINSTALL_COMPLETE_WITH_REBOOT", WindowsEventKind.Install, "Removal succeeded, restart required.", UpdateState.Unknown),
        new(225, "AGENT_UNINSTALL_KILLED", WindowsEventKind.Install, "Removal took too long and was stopped.", UpdateState.Failed),

        new(521, "AGENT_COMMIT_STARTED", WindowsEventKind.Commit, "Completion of the prepared update started."),
        new(522, "AGENT_COMMIT_FAILED", WindowsEventKind.Commit, "Completion of the prepared update failed.", UpdateState.Failed),
        new(523, "AGENT_COMMIT_SUCCEEDED", WindowsEventKind.Commit, "Completion of the prepared update succeeded."),
        new(524, "AGENT_COMMIT_CANCEL", WindowsEventKind.Commit, "Completion of the prepared update was canceled."),
        new(525, "AGENT_COMMIT_KILLED", WindowsEventKind.Commit, "Completion of the prepared update was stopped.", UpdateState.Failed),

        new(541, "AGENT_REVERT_FAILED", WindowsEventKind.Revert, "Going back to the previous state failed.", UpdateState.Failed),
        new(542, "AGENT_REVERT_SUCCEEDED", WindowsEventKind.Revert, "The previous state was restored.", UpdateState.Unknown),
        new(543, "AGENT_REVERT_CANCEL", WindowsEventKind.Revert, "Going back to the previous state was canceled by the user."),
        new(544, "AGENT_REVERT_COMPLETE_WITH_REBOOT", WindowsEventKind.Revert, "The previous state was restored, restart required.", UpdateState.Unknown),
        new(545, "AGENT_REVERT_KILLED", WindowsEventKind.Revert, "Going back to the previous state was stopped.", UpdateState.Failed),
        new(546, "AGENT_REVERT_STARTED", WindowsEventKind.Revert, "Going back to the previous state started."),

        new(185, "AGENT_INSTALL_HIDE", WindowsEventKind.Visibility, "A user hid an update."),
        new(196, "AGENT_INSTALL_UNHIDE", WindowsEventKind.Visibility, "A user unhid an update."),

        new(201, "AGENT_INSTALLING_PENDING", WindowsEventKind.Misc, "The update service is about to update itself."),
        new(202, "AU_REBOOT_COMPLETED", WindowsEventKind.Misc, "Restart after an installation completed."),
    ];
}
