namespace Besm6.Runtime;

/// <summary>
/// ES-EVM OSA adapter register model (reference model). Disabled by default,
/// matching the reference configuration: reads return 0 and writes are ignored.
/// When enabled, only the documented registers exist and unknown accesses are
/// guest faults (STOP_UNIMPLEMENTED in reference).
/// </summary>
public sealed partial class SupervisorIoController
{
    private bool _osaEnabled;
    private uint _osaRequest;
    private uint _osaMask;
    private ulong _osaDescriptor;
    private ulong _osaCount;
    private readonly ulong[] _osaControl = new ulong[2];
    private readonly ulong[] _osaLast = new ulong[32];

    public bool OsaEnabled => _osaEnabled;
    public uint OsaRequest => _osaRequest;
    public uint OsaMask => _osaMask;
    public ulong OsaDescriptor => _osaDescriptor;
    public ulong OsaCount => _osaCount;
    public ulong OsaControl(int index) => _osaControl[index];
    public ulong OsaLastWrite(int register) => _osaLast[register];

    /// <summary>Enable/disable and reset the OSA register block (reference osa_reset).</summary>
    public void ConfigureOsa(bool enabled = true)
    {
        _osaEnabled = enabled;
        _osaRequest = _osaMask = 0;
        _osaDescriptor = _osaCount = 0;
        _osaControl[0] = _osaControl[1] = 0;
        Array.Clear(_osaLast);
    }

    /// <summary>Host-side adapter hook: set request bits as ESA-6 would.</summary>
    public void SetOsaRequest(uint bits) => _osaRequest = bits & 0xFFFFFF;

    private void OsaWrite(int register, ulong value)
    {
        if (!_osaEnabled) return;
        _osaLast[register] = value;
        switch (register)
        {
            case 0: // 0200: reset of the link
                _osaRequest = 0;
                break;
            case 1: // 0201: transfer descriptor
                _osaDescriptor = value;
                break;
            case 2: // 0202: acknowledge request bit 7
            case 12: // 0214: acknowledge request bit 10
            case 14: // 0216: transfer start, variant
            case 25: // 0231: from adapter
                break;
            case 17: // 0221: byte count - 1
                _osaCount = value;
                break;
            case 24: // 0230: clear request bits written as zero
                _osaRequest &= (uint)value & 0xFFFFFF;
                break;
            case 26: // 0232: control word pair
            case 27: // 0233
                _osaControl[register - 26] = value;
                break;
            case 28: // 0234: request mask
                _osaMask = (uint)value & 0xFFFFFF;
                break;
            default:
                throw UnimplementedDevice((uint)(128 + register));
        }
    }

    private uint OsaRead(int register)
    {
        if (!_osaEnabled) return 0;
        if (register == 24) return _osaRequest; // 04230: request bits
        throw UnimplementedDevice((uint)(2176 + register));
    }
}
