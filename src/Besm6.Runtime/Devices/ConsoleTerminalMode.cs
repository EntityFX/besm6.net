namespace Besm6.Runtime.Devices;

/// <summary>
/// State of a parallel (Consul-interface) line, matching reference
/// <c>reference model</c> <c>TTY_STATE_MASK</c>.
/// <see cref="Vidi"/> is the Videoton-340 state (<c>TTY_VT340_STATE</c>) that
/// <c>attach ttyN console</c> selects on a fresh unit; it accepts KOI-7 and even
/// parity. <see cref="Consul"/> is a plain Consul-254 (<c>TTY_CONSUL_STATE</c>):
/// its own key codes and odd parity over all eight bits.
/// </summary>
public enum ConsoleTerminalMode
{
    Vidi = 0,
    Consul = 1,
}
