using BorgStudio.Server.Application.Maintenance;
using BorgStudio.Server.Web.Resources;

namespace BorgStudio.Server.Web.Localization;

internal sealed class MaintenanceTexts : IMaintenanceTexts
{
    public string IntervalInvalid => Strings.ErrorMaintenanceInterval;

    public string WindowInvalid => Strings.ErrorMaintenanceWindow;

    public string RuleInvalid => Strings.ErrorMaintenanceRule;

    public string RuleDuplicate => Strings.ErrorMaintenanceRuleDuplicate;

    public string RuleOfSomeoneElse => Strings.ErrorMaintenanceRuleOfSomeoneElse;

    public string NoRules => Strings.ErrorMaintenanceNoRules;

    public string NoArchivesChosen => Strings.ErrorMaintenanceNoArchives;

    public string ServerCannotRead => Strings.MaintenanceNeedsPassphrase;

    public string Restarted => Strings.MaintenanceRestarted;
}
