using System.Net;
using System.Text;
using Purgo.Core;
using Purgo.Models;

namespace Purgo.Services;

public static class ExportService
{
    public static void ToCsv(IEnumerable<InstalledProgram> programs, string file)
    {
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder();
        sb.AppendLine("Name,Publisher,Version,Installed,Size (bytes),Architecture,Scope,Installer,Location,Uninstall command,Registry key");
        foreach (var p in programs)
        {
            sb.AppendLine(string.Join(",", Q(p.Name), Q(p.Publisher), Q(p.Version), Q(p.DateText), p.SizeBytes,
                Q(p.Architecture), Q(p.Scope), Q(p.InstallerType), Q(p.InstallLocation), Q(p.UninstallString), Q(p.RegistryKey)));
        }
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
    }

    public static void ToHtml(IReadOnlyList<InstalledProgram> programs, string file)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
        long total = programs.Sum(p => p.SizeBytes);
        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Installed programs</title>
            <style>
            body{font:13px/1.45 "Segoe UI",system-ui,sans-serif;margin:32px;color:#1d2125;background:#fff}
            h1{font-size:20px;margin:0 0 4px}p{margin:0 0 20px;color:#5c646d}
            table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:7px 10px;border-bottom:1px solid #e5e8eb;vertical-align:top}
            th{font-size:12px;color:#5c646d;font-weight:600;background:#f6f7f8;position:sticky;top:0}
            td.n{text-align:right;font-variant-numeric:tabular-nums;white-space:nowrap}td.m{color:#5c646d}
            </style></head><body>
            """);
        sb.Append($"<h1>Installed programs</h1><p>{H(Environment.MachineName)} · {programs.Count} programs · {Format.Size(total)} · exported {DateTime.Now:yyyy-MM-dd HH:mm}</p>");
        sb.Append("<table><thead><tr><th>Name</th><th>Publisher</th><th>Version</th><th>Installed</th><th>Size</th><th>Type</th><th>Location</th></tr></thead><tbody>");
        foreach (var p in programs)
            sb.Append($"<tr><td>{H(p.Name)}</td><td class=m>{H(p.Publisher)}</td><td class=m>{H(p.Version)}</td><td class=m>{H(p.DateText)}</td>" +
                      $"<td class=n>{H(p.SizeText)}</td><td class=m>{H(p.InstallerType)}</td><td class=m>{H(p.InstallLocation)}</td></tr>");
        sb.Append("</tbody></table></body></html>");
        File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
    }
}
