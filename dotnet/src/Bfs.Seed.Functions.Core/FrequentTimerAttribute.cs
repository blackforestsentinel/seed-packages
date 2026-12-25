namespace Bfs.Seed.Functions.Core;

/// <summary>
/// Begründet, warum eine Timer-Function öfter als alle 12 Stunden läuft, und nennt, wer das wollte.
/// Ohne diese Angabe bricht der Build ab (SEEDCOST001, Analyzer aus Bfs.Seed.Auth).
/// </summary>
/// <remarks>
/// Jeder Lauf weckt die App, schreibt Logs und fragt meist weitere Dienste ab, auch nachts und ohne
/// Nutzer. Das soll eine bewusste Entscheidung sein. Zur Laufzeit hat das Attribut keine Wirkung.
/// </remarks>
/// <example>
/// <code>
/// [Function("SyncApprovals")]
/// [FrequentTimer("Freigaben sollen nach höchstens 5 Minuten sichtbar sein.", RequestedBy = "Team Einkauf")]
/// public Task Run([TimerTrigger("0 */5 * * * *")] TimerInfo timer) => …
/// </code>
/// </example>
/// <param name="reason">Fachlicher Grund für den Takt, mindestens 10 Zeichen.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class FrequentTimerAttribute(string reason) : Attribute
{
    /// <summary>Fachlicher Grund für den Takt.</summary>
    public string Reason { get; } = reason;

    /// <summary>Person oder Team, das diesen Takt ausdrücklich wollte. Pflicht (SEEDCOST002).</summary>
    public string? RequestedBy { get; set; }
}
