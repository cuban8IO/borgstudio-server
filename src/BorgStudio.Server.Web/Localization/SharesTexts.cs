using BorgStudio.Server.Application.Shares;
using BorgStudio.Server.Web.Resources;

namespace BorgStudio.Server.Web.Localization;

internal sealed class SharesTexts : ISharesTexts
{
    public string MountNotAvailable => Strings.ErrorMountNotAvailable;

    public string SmbNotAvailable => Strings.ErrorSmbNotAvailable;

    public string MountFailed => Strings.ErrorMountFailed;

    public string ArchiveUnknown => Strings.ErrorArchiveUnknown;

    public string PasswordInvalid => Strings.ErrorSmbPasswordInvalid;

    public string IdleInvalid => Strings.ErrorMountIdleInvalid;

    public string NfsNotAvailable => Strings.ErrorNfsNotAvailable;

    public string NfsClientsInvalid => Strings.ErrorNfsClientsInvalid;
}
