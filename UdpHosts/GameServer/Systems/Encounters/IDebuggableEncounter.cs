using System.Collections.Generic;

namespace GameServer.Systems.Encounters;

/// <summary>
///     An encounter the <c>encounter</c> admin command can inspect and drive. The answers go back to the admin as
///     chat lines.
/// </summary>
public interface IDebuggableEncounter : IEncounter
{
    string Name { get; }

    /// <summary>The steps <see cref="JumpTo" /> takes, in their order.</summary>
    IReadOnlyList<string> Steps { get; }

    string Describe();

    string Restart();

    /// <summary>Starts over and skips ahead to the step, to test it without playing everything before.</summary>
    string JumpTo(string step);

    /// <summary>A message for the running encounter, e.g. to spawn a wave now. Unknown ones get the known ones back.</summary>
    string Send(string message, IReadOnlyList<string> arguments);
}
