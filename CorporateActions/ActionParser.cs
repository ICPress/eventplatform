using AngleSharp.Html.Parser;
using Platform.Valuation;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace EventPlatform.CorporateActions;

public sealed class ActionParser
{
    public List<CorporateAction> Parse(string html)
    {
        var doc=new HtmlParser().ParseDocument(html);var result=new List<CorporateAction>();
        foreach(var row in doc.QuerySelectorAll("table tbody tr"))
        {
            var cells=row.QuerySelectorAll("td").Select(c=>Regex.Replace(c.TextContent,"\\s+"," ").Trim()).ToArray();
            if(cells.Length<4||!DateTime.TryParseExact(cells[0],"MMM d, yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))continue;
            var a=new CorporateAction{EffectiveDate=date,OldSymbol=cells[1],Description=cells[3],CreatedAt=DateTime.UtcNow};
            var rename=Regex.Match(a.Description,@"^([A-Z0-9.\-]+) ticker symbol changed to ([A-Z0-9.\-]+)$");
            var split=Regex.Match(a.Description,@"^([A-Z0-9.\-]+) (?:reverse )?stock split:\s*([\d.,]+) for ([\d.,]+)$");
            var merger=Regex.Match(a.Description,@"^([A-Z0-9.\-]+) was acquired by (.+)$");
            if(rename.Success){a.EventType="Rename";a.OldSymbol=rename.Groups[1].Value;a.NewSymbol=rename.Groups[2].Value;}
            else if(split.Success)
            {
                a.EventType="Split";a.OldSymbol=split.Groups[1].Value;
                if(!double.TryParse(split.Groups[2].Value,NumberStyles.Number,CultureInfo.InvariantCulture,out var num)||!double.TryParse(split.Groups[3].Value,NumberStyles.Number,CultureInfo.InvariantCulture,out var den)||num<=0||den<=0)continue;
                a.SplitRatio=num/den;
            }
            else if(merger.Success){a.EventType="Merger";a.OldSymbol=merger.Groups[1].Value;var target=merger.Groups[2].Value;a.NewSymbol=Regex.IsMatch(target,@"^[A-Z][A-Z0-9.\-]{0,15}$")?target:null;}
            else if(cells[2].Contains("Delist",StringComparison.OrdinalIgnoreCase))a.EventType="Delisting";
            else continue;
            a.EventKey=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{date:yyyy-MM-dd}|{a.EventType}|{a.OldSymbol}|{a.NewSymbol}|{a.Description}"))).ToLowerInvariant();result.Add(a);
        }
        if(result.Count==0)throw new InvalidOperationException("No supported action rows; keeping previous coverage and checkpoint unchanged.");
        return result;
    }
}
