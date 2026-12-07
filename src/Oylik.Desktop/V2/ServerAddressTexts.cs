using Oylik.Client.Connection;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>B4 (3d): <see cref="AddressCheck"/> natijasi matni — o'rnatish, «Server yo'q» va Sozlamalar uchun bir xil.</summary>
public static class ServerAddressTexts
{
    public static string? Problem(AddressCheckResult check) => check.Problem switch
    {
        AddressProblem.None => null,
        AddressProblem.Required => Strings.ServerUrlRequired,
        AddressProblem.Invalid => Strings.ServerUrlInvalid,
        AddressProblem.Differ => Strings.ServerAddressesDiffer,
        AddressProblem.OldProtocol => Strings.V2NotSupported,
        AddressProblem.OtherServer => Strings.ServerAddressOtherServer(check.ForeignUrl ?? ""),
        _ => Strings.ServerUnreachable(check.Error ?? ""),
    };
}
