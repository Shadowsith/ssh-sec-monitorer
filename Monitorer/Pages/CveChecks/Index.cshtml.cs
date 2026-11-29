using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Monitorer.Data;
using Monitorer.Data.Dto;
using Monitorer.Extensions;
using Monitorer.Services;

namespace Monitorer.Pages.CveChecks;

public class IndexModel : PageModel
{
    private readonly CveCheckService _checks;
    private readonly CveCheckRunnerService _runner;
    private readonly CveFindingService _findings;
    private readonly IStringLocalizer _l;

    public IndexModel(CveCheckService checks, CveCheckRunnerService runner, CveFindingService findings, IStringLocalizer l)
    {
        _checks = checks;
        _runner = runner;
        _findings = findings;
        _l = l;
    }

    /// <summary>?baseline=true also lists the CVEs stored silently on first runs.</summary>
    [BindProperty(SupportsGet = true, Name = "baseline")]
    public bool ShowBaseline { get; set; }

    /// <summary>?q=… searches all stored CVEs (ID, title, description, keyword, check name).</summary>
    [BindProperty(SupportsGet = true, Name = "q")]
    public string? Search { get; set; }

    /// <summary>?all=true also lists the acknowledged CVEs (default: only the open, alarmed ones).</summary>
    [BindProperty(SupportsGet = true, Name = "all")]
    public bool ShowAll { get; set; }

    /// <summary>?sort=date lists the CVEs of each group newest first (default: most severe first).</summary>
    [BindProperty(SupportsGet = true, Name = "sort")]
    public string? Sort { get; set; }

    public bool SortByDate => Sort == Monitorer.Controllers.CveChecksController.SortByDate;

    /// <summary>?min=N lists only CVEs with a CVSS score >= N (see <see cref="CveSeverity.FilterScore"/>).</summary>
    [BindProperty(SupportsGet = true, Name = "min")]
    public int? MinCvss { get; set; }

    /// <summary>?since=yyyy-MM-dd lists only CVEs published (or, without a date, first seen) on or after that day.</summary>
    [BindProperty(SupportsGet = true, Name = "since")]
    public DateOnly? Since { get; set; }

    /// <summary>A search term, severity or date: searches (with "show all" every stored CVE) and opens every group.</summary>
    public bool IsSearching => !string.IsNullOrWhiteSpace(Search) || MinCvss is not null || Since is not null;

    public bool IsFiltered => IsSearching || ShowAll || SortByDate;

    public List<CveCheckDto> Checks { get; private set; } = [];

    /// <summary>Found CVEs per check + keyword (see <see cref="CveFindingService.GetForPage"/>).</summary>
    public List<CveFindingGroupDto> FindingGroups { get; private set; } = [];

    /// <summary>
    /// <see cref="ViewRouteData"/> plus the form's own values. A form must not combine asp-route-* with
    /// asp-all-route-data: the latter replaces the whole dictionary and the asp-route-* values are lost.
    /// </summary>
    public Dictionary<string, string> ViewRouteWith(params (string Key, string Value)[] values)
    {
        var data = ViewRouteData;
        foreach (var (key, value) in values)
            data[key] = value;
        return data;
    }

    /// <summary>Query of the current view (a new dictionary each time), so the post handlers return to it.</summary>
    public Dictionary<string, string> ViewRouteData
    {
        get
        {
            var data = new Dictionary<string, string>();
            if (ShowBaseline) data["baseline"] = "true";
            if (!string.IsNullOrWhiteSpace(Search)) data["q"] = Search.Trim();
            if (ShowAll) data["all"] = "true";
            if (SortByDate) data["sort"] = Monitorer.Controllers.CveChecksController.SortByDate;
            if (MinCvss is not null) data["min"] = MinCvss.Value.ToString();
            if (Since is not null) data["since"] = Since.Value.ToString("yyyy-MM-dd");
            return data;
        }
    }

    public async Task OnGetAsync()
    {
        Checks = (await _checks.GetAll()).Value ?? [];
        FindingGroups = (await _findings.GetForPage(ShowAll, ShowBaseline, Search, MinCvss, Since, SortByDate)).Value ?? [];
    }

    public async Task<IActionResult> OnPostRunAsync(int id, CancellationToken ct)
    {
        var result = await _runner.RunNow(id, ct);
        TempData[result.IsSuccess ? "Success" : "Error"] = result.IsSuccess
            ? _l["cveChecks.ran", result.Value!.Name, _l[MonitorStatus.TextKey(result.Value.LastStatus)].Value, result.Value.LastMessage ?? ""].Value
            : result.Message;
        return BackToView();
    }

    /// <summary>Acknowledges all open CVEs of a check, or only of one of its keywords.</summary>
    public async Task<IActionResult> OnPostAcknowledgeGroupAsync(int checkId, string? keyword)
    {
        var result = await _findings.AcknowledgeGroup(checkId, keyword, User.GetDisplayName());
        TempData[result.IsSuccess ? "Success" : "Error"] =
            result.IsSuccess ? _l["cveChecks.groupAcknowledged", result.Value].Value : result.Message;
        return BackToView();
    }

    public async Task<IActionResult> OnPostAcknowledgeAsync(string cveId)
    {
        var result = await _findings.Acknowledge(cveId, User.GetDisplayName());
        TempData[result.IsSuccess ? "Success" : "Error"] =
            result.IsSuccess ? _l["cveChecks.acknowledged", cveId].Value : result.Message;
        return BackToView();
    }

    private RedirectToPageResult BackToView() =>
        RedirectToPage(new RouteValueDictionary(ViewRouteData.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)));
}
