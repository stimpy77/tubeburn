namespace TubeBurn.BlurayAuthoring;

/// <summary>
/// One 12-byte HDMV navigation command, used by movie objects and menu buttons.
/// Layout: operand count (3 bits), group (2), subgroup (3), immediate flags (2), branch option,
/// compare option, set option, destination (32), source (32).
/// </summary>
internal readonly record struct HdmvCommand(uint Instruction, uint Destination, uint Source = 0)
{
    /// <summary>General purpose registers hold what the disc must remember between menus and playback.</summary>
    public static uint Gpr(int number) => (uint)number;

    /// <summary>Player status registers, such as the playlist item being played.</summary>
    public static uint Psr(int number) => 0x80000000u | (uint)number;

    public static HdmvCommand Set(uint register, uint value) => new(0x50400001, register, value);
    public static HdmvCommand Copy(uint register, uint source) => new(0x50000001, register, source);

    /// <summary>Runs the next command only if the register is at least <paramref name="value"/>.</summary>
    public static HdmvCommand IfAtLeast(uint register, uint value) => new(0x48400400, register, value);

    public static HdmvCommand JumpObject(int movieObject) => new(0x21800000, (uint)movieObject);
    public static HdmvCommand JumpObjectIn(uint register) => new(0x21000000, register);
    public static HdmvCommand JumpTitle(int title) => new(0x21810000, (uint)title);
    public static HdmvCommand PlayPlaylist(int playlist) => new(0x22800000, (uint)playlist);
    public static HdmvCommand PlayPlaylistAtMarkIn(int playlist, uint register) => new(0x42820000, (uint)playlist, register);

    public void WriteTo(ByteWriter writer) => writer.U32(Instruction).U32(Destination).U32(Source);
}
