using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using MySql.Data.MySqlClient;
using Platform.Valuation;
namespace EventPlatform.Valuation;
public sealed class EcbCurrencyProcessor(HttpClient http,TimeProvider? clock=null)
{
 readonly TimeProvider time=clock??TimeProvider.System;
 public static List<CurrencyRate> Parse(string xml,string source,DateTime today)
 {
  using var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=32*1024*1024});var doc=XDocument.Load(reader);var result=new List<CurrencyRate>();var dates=new HashSet<DateTime>();
  foreach(var day in doc.Descendants().Where(e=>e.Name.LocalName=="Cube"&&e.Attribute("time") is not null))
  {
   if(!DateTime.TryParseExact((string?)day.Attribute("time"),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))throw new InvalidDataException("Invalid ECB rate date");if(date>today.Date)continue;if(!dates.Add(date))throw new InvalidDataException("Duplicated ECB rate date");
   var values=new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase){{"EUR",1}};
   foreach(var cube in day.Elements().Where(e=>e.Name.LocalName=="Cube")){
    var code=((string?)cube.Attribute("currency")??"").ToUpperInvariant();
    if(code.Length!=3||code.Any(c=>c<'A'||c>'Z')||!double.TryParse((string?)cube.Attribute("rate"),NumberStyles.Float,CultureInfo.InvariantCulture,out var rate)||!double.IsFinite(rate)||rate<=0||!values.TryAdd(code,rate))throw new InvalidDataException("Invalid or duplicated ECB currency rate");
   }
   if(!values.TryGetValue("USD",out var usd))throw new InvalidDataException("ECB day is missing USD cross-rate anchor");
   foreach(var (code,units) in values){var cross=usd/units;if(!double.IsFinite(cross)||cross<=0)throw new InvalidDataException("Invalid ECB USD cross rate");result.Add(new(){CurrencyCode=code,RateDate=date,UnitsPerEur=units,UsdPerUnit=cross,SourceUrl=source});}
  }
  if(result.Count==0)throw new InvalidDataException("ECB feed has no usable dated rates");return result;
 }
 async Task<string> Download(string url)
 {
  if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!(uri.Host=="ecb.europa.eu"||uri.Host.EndsWith(".ecb.europa.eu",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("ECB source must use HTTPS on an ECB host");
  using var response=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead);response.EnsureSuccessStatusCode();if(response.Content.Headers.ContentLength>32*1024*1024)throw new InvalidDataException("ECB payload too large");
  await using var stream=await response.Content.ReadAsStreamAsync();using var buffer=new MemoryStream();var chunk=new byte[32768];int n;while((n=await stream.ReadAsync(chunk))>0){if(buffer.Length+n>32*1024*1024)throw new InvalidDataException("ECB payload too large");buffer.Write(chunk,0,n);}return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
 }
 public async Task RunIfDueAsync(MySqlConnection c,bool force=false,string? suppliedHistory=null,string? suppliedDaily=null,string? suppliedRecent=null)
 {
  if(Convert.ToInt32(await new MySqlCommand("SELECT GET_LOCK(CONCAT(DATABASE(),':valuation-v4'),0)",c).ExecuteScalarAsync())!=1)throw new InvalidOperationException("Another financial worker holds the valuation lock");
  try{
   var config=await new FinancialRepository(c).Configuration();var now=time.GetUtcNow().UtcDateTime;
   if(!config.FxEnabled||!force&&config.FxLastRefreshAt.HasValue&&(now-config.FxLastRefreshAt.Value).TotalSeconds<config.FxRefreshSeconds)return;
   try{
    var lastUsd=(await SqlStore.Query<CurrencyConfiguration>(c,"SELECT * FROM valuation_currency_config WHERE currency_code='USD'")).FirstOrDefault();
    var history=!config.FxHistoryLoadedAt.HasValue||lastUsd?.RateDate is null||(now.Date-lastUsd.RateDate.Value).TotalDays>80;
    var daily=Parse(suppliedDaily??await Download(config.FxDailyUrl),config.FxDailyUrl,now);
    if((now.Date-daily.Max(r=>r.RateDate)).TotalDays>config.FxMaximumGapDays)throw new InvalidDataException("ECB latest rate date is stale");
    var series=history?Parse(suppliedHistory??await Download(config.FxHistoryUrl),config.FxHistoryUrl,now):Parse(suppliedRecent??await Download(config.FxRecentUrl),config.FxRecentUrl,now);
    var all=series.Concat(daily).GroupBy(r=>(r.CurrencyCode,r.RateDate)).Select(g=>g.Last()).ToList();
    var existing=await SqlStore.Query<CurrencyRate>(c,"SELECT * FROM valuation_currency_rate");var lookup=existing.ToDictionary(r=>(r.CurrencyCode,r.RateDate));
    var changed=all.Where(r=>!lookup.TryGetValue((r.CurrencyCode,r.RateDate),out var prior)||prior.UnitsPerEur!=r.UnitsPerEur||prior.UsdPerUnit!=r.UsdPerUnit).ToList();
    await using var tx=(MySqlTransaction)await c.BeginTransactionAsync();
    foreach(var batch in changed.Chunk(250)){
     using var cmd=new MySqlCommand(){Connection=c,Transaction=tx,CommandTimeout=120};var values=new List<string>();var i=0;
     foreach(var row in batch){var k=i++;values.Add($"(@c{k},@d{k},@e{k},@u{k},@s{k},@n)");cmd.Parameters.AddWithValue("@c"+k,row.CurrencyCode);cmd.Parameters.AddWithValue("@d"+k,row.RateDate);cmd.Parameters.AddWithValue("@e"+k,row.UnitsPerEur);cmd.Parameters.AddWithValue("@u"+k,row.UsdPerUnit);cmd.Parameters.AddWithValue("@s"+k,row.SourceUrl);}
     cmd.Parameters.AddWithValue("@n",now);cmd.CommandText="INSERT INTO valuation_currency_rate(currency_code,rate_date,units_per_eur,usd_per_unit,source_url,updated_at) VALUES "+string.Join(',',values)+" ON DUPLICATE KEY UPDATE units_per_eur=VALUES(units_per_eur),usd_per_unit=VALUES(usd_per_unit),source_url=VALUES(source_url),updated_at=VALUES(updated_at)";await cmd.ExecuteNonQueryAsync();
    }
    await SqlStore.Execute(c,"UPDATE valuation_currency_config SET is_current=0",tx);
    foreach(var row in all.GroupBy(r=>r.CurrencyCode).Select(g=>g.OrderByDescending(r=>r.RateDate).First()))
     await SqlStore.Execute(c,"INSERT INTO valuation_currency_config(currency_code,name,enabled,is_current,units_per_eur,usd_per_unit,rate_date,source_url,updated_at) VALUES(@c,@c,1,@current,@e,@u,@d,@s,@now) ON DUPLICATE KEY UPDATE is_current=VALUES(is_current),units_per_eur=VALUES(units_per_eur),usd_per_unit=VALUES(usd_per_unit),rate_date=VALUES(rate_date),source_url=VALUES(source_url),updated_at=VALUES(updated_at)",tx,("@c",row.CurrencyCode),("@current",daily.Any(d=>d.CurrencyCode==row.CurrencyCode)),("@e",row.UnitsPerEur),("@u",row.UsdPerUnit),("@d",row.RateDate),("@s",row.SourceUrl),("@now",now));
    if(changed.Count>0)await SqlStore.Execute(c,"INSERT INTO valuation_report_retry(report_id,next_attempt_at,attempts,reason) SELECT report_id,@now,0,'ECB conversion coverage or rates changed' FROM financial_report WHERE period_end_date>=@first AND COALESCE(period_start_date,period_end_date)<=@last ON DUPLICATE KEY UPDATE next_attempt_at=VALUES(next_attempt_at),reason=VALUES(reason)",tx,("@now",now),("@first",changed.Min(r=>r.RateDate)),("@last",changed.Max(r=>r.RateDate)));
    await SqlStore.Execute(c,"UPDATE valuation_runtime_config SET fx_last_refresh_at=@now,fx_history_loaded_at=COALESCE(fx_history_loaded_at,@now),fx_last_status=@status WHERE id=1",tx,("@now",now),("@status",$"ECB {daily.Max(r=>r.RateDate):yyyy-MM-dd}; {changed.Count} rate rows changed; {daily.Select(r=>r.CurrencyCode).Distinct().Count()} current currencies"));await tx.CommitAsync();
   }catch(Exception e){await SqlStore.Execute(c,"UPDATE valuation_runtime_config SET fx_last_refresh_at=@now,fx_last_status=@status WHERE id=1",null,("@now",now),("@status",("ECB refresh failed: "+e.Message)[..Math.Min(500,20+e.Message.Length)]));throw;}
  }finally{await new MySqlCommand("SELECT RELEASE_LOCK(CONCAT(DATABASE(),':valuation-v4'))",c).ExecuteScalarAsync();}
 }
}
