using System.Buffers.Binary;
using System.Security.Cryptography;
using AgentBrook.A2A.Core.Peers;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Media.Imaging;
using MascotLab;

namespace AgentBrook.Helper.Views;

// Profile.Icon carries the PNG for compatibility. Never use a legacy personal photo
// for a droplet: its bytes must match the current outfit's published fingerprint.
internal sealed record MascotPortrait(PeerMascot Mascot, string? Png)
{
    private const int Side = 128;
    private const string Prefix = "data:image/png;base64,";
    internal static readonly MascotPortrait Hidden = new(new PeerMascot(1, 0, 0, 0), null);

    internal static MascotPortrait Create(Outfit look)
    {
        var ids = new PeerMascot(1, look.Body, look.Hat, look.Coat);
        try
        {
            using var target = new RenderTargetBitmap(new PixelSize(Side, Side), new Vector(96, 96));
            using (var dc = target.CreateDrawingContext())
                A2AAvatarView.DrawOutfit(dc, look, new Size(Side, Side));
            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            var bytes = stream.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            try
            {
                var dir = Directory.CreateDirectory(Path.Combine(UiPrefs.WorkspaceDir(), "a2a"));
                File.WriteAllBytes(Path.Combine(dir.FullName, "mascot.png"), bytes);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[mascot] Local thumbnail: {ex.Message}"); }
            return new(ids with { PortraitHash = hash }, Prefix + Convert.ToBase64String(bytes));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mascot] Using layer IDs: {ex.Message}");
            return new(ids, null);
        }
    }

    internal static MascotPortrait? FromPeer(PeerNode peer, PeerMascot? look)
    {
        if (peer.TrustState != PeerTrustState.Trusted || look?.PortraitHash is not { Length: 64 }
            || peer.Icon is not { Length: > 48 and <= 98304 } png
            || !png.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        return new(look, png);
    }

    internal static string? CacheKey(string? icon)
    {
        if (icon is not { Length: > 48 and <= 98304 } || !icon.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(icon[Prefix.Length..]))); }
        catch (FormatException) { return null; }
    }

    internal Bitmap? Decode()
    {
        if (Png is null) return null;
        try
        {
            var bytes = Convert.FromBase64String(Png[Prefix.Length..]);
            if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10})
                || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) != Side
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) != Side
                || Convert.ToHexString(SHA256.HashData(bytes)) != Mascot.PortraitHash) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        }
        catch (Exception) { return null; } // Keep the independently validated layer IDs.
    }
}
