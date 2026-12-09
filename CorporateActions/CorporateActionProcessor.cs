using MySql.Data.MySqlClient;
using Platform.Valuation;
using System.Security.Cryptography;
using System.Text;
namespace EventPlatform.CorporateActions;

public sealed class CorporateActionProcessor(HttpClient http,TimeProvider? clock=null)
{
    readonly TimeProvider time=clock??TimeProvider.System;
    public sealed class FeedState{public int Id{get;set;}public string UniverseHash{get;set;}="";public DateTime? LatestHandledDate{get;set;}public DateTime? ScannedAt{get;set;}public DateTime? VisibleFrom{get;set;}}
    public async Task RunIfDueAsync(MySqlConnection c,bool force=false,string? suppliedHtml=null)
    {
        using var acquire=new MySqlCommand("SELECT GET_LOCK(CONCAT(DATABASE(),':valuation-v4'),0)",c);
        if(Convert.ToInt32(await acquire.ExecuteScalarAsync())!=1)throw new InvalidOperationException("Another worker is updating corporate actions or valuations");
        try{await RunCore(c,force,suppliedHtml);}finally{using var release=new MySqlCommand("SELECT RELEASE_LOCK(CONCAT(DATABASE(),':valuation-v4'))",c);await release.ExecuteScalarAsync();}
    }
    async Task RunCore(MySqlConnection c,bool force,string? suppliedHtml)
    {
        var repository=new FinancialRepository(c);var config=await repository.Configuration();var now=time.GetUtcNow().UtcDateTime;
        if(!force&&config.LastActionScanAt.HasValue&&(now-config.LastActionScanAt.Value).TotalSeconds<config.CorporateActionRefreshSeconds)return;
        var zone=TimeZoneInfo.FindSystemTimeZoneById("America/New_York");var today=TimeZoneInfo.ConvertTimeFromUtc(now,zone).Date;
        // Exclude today's provider writes using a UTC boundary corresponding to the market day.
        var dayStart=TimeZoneInfo.ConvertTimeToUtc(today,zone);
        var html=suppliedHtml??await http.GetStringAsync("https://stockanalysis.com/actions/");
        var all=new ActionParser().Parse(html);var visible=all.Min(a=>a.EffectiveDate).Date.AddDays(1); // truncated oldest day is not certified complete
        var active=await repository.Tickers();var archived=await SqlStore.Query<TickerIdentity>(c,"SELECT * FROM stock_ticker_archived");
        var identities=active.Concat(archived).ToList();
        var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',identities.OrderBy(t=>t.StockTickerId).Select(t=>$"{t.StockTickerId}:{t.TickerSymbol}:{t.OldestReportStart:yyyyMMdd}")))));
        var previous=(await SqlStore.Query<FeedState>(c,"SELECT * FROM stock_action_feed_state WHERE id=1")).FirstOrDefault();
        var candidates=all.Where(a=>a.EffectiveDate<=today).OrderBy(a=>a.EffectiveDate).ThenBy(a=>a.EventType=="Split"?0:a.EventType=="Rename"?1:2).ToList();
        // Only a completed scan of the same universe permits stopping; process every sibling on the boundary date.
        if(previous?.UniverseHash==hash&&previous.LatestHandledDate.HasValue)candidates=candidates.Where(a=>a.EffectiveDate>=previous.LatestHandledDate).ToList();
        var renameMap=all.Where(a=>a.EventType=="Rename"&&a.EffectiveDate<=today&&a.OldSymbol!=a.NewSymbol).GroupBy(a=>a.OldSymbol).Where(g=>g.Select(a=>a.NewSymbol).Distinct().Count()==1).ToDictionary(g=>g.Key,g=>g.OrderBy(a=>a.EffectiveDate).Last().NewSymbol!);
        bool IsAlias(string old,string current){var seen=new HashSet<string>();while(seen.Add(old)&&renameMap.TryGetValue(old,out var next)){if(next==current)return true;old=next;}return false;}
        var failed=false;
        foreach(var action in candidates)
        {
            var matches=identities.Where(t=>t.CountryCode=="US"&&t.TickerSymbol==action.OldSymbol).ToList();
            if(matches.Count==0&&action.EventType=="Split")matches=active.Where(t=>t.CountryCode=="US"&&IsAlias(action.OldSymbol,t.TickerSymbol)).ToList();
            if(matches.Count!=1){if(matches.Count>1)failed=true;continue;} // ambiguity is never a licence to retire a listing
            var ticker=matches[0];var floor=ticker.OldestReportStart?.Date??today.AddDays(-config.NoReportHistoryDays);
            if(action.EffectiveDate<floor)continue;
            var exists=await SqlStore.Query<CorporateAction>(c,"SELECT * FROM stock_ticker_event WHERE stock_ticker_id=@id AND event_key=@key",null,("@id",ticker.StockTickerId),("@key",action.EventKey));
            if(exists.Any(e=>e.Status=="Applied"))continue;
            // Multi-acquirer rows identify a merger but do not identify a unique successor listing.
            if(action.EventType=="Merger"&&all.Where(a=>a.EventType=="Merger"&&a.OldSymbol==action.OldSymbol&&a.EffectiveDate==action.EffectiveDate).Select(a=>a.Description).Distinct().Count()>1)action.NewSymbol=null;
            try{await Apply(c,ticker,action,now,dayStart);}
            catch(Exception e){failed=true;Console.Error.WriteLine($"Corporate action {action.OldSymbol} {action.EffectiveDate:yyyy-MM-dd}: {e.Message}");}
        }
        foreach(var t in identities)
        {
            var from=t.OldestReportStart?.Date??today.AddDays(-config.NoReportHistoryDays);
            await SqlStore.Save(c,"stock_action_coverage",new ActionCoverage{StockTickerId=t.StockTickerId,RequiredFrom=from,VisibleFrom=visible,CheckedThrough=today,IsComplete=from>=visible&&!failed,Description=from<visible?"Retained report history extends before the public page; older action coverage is unverified.":failed?"At least one action requires identity or database review.":"Visible public action history processed through the current market date."});
        }
        await SqlStore.Execute(c,"UPDATE valuation_runtime_config SET last_action_scan_at=@now,last_action_status=@status WHERE id=1",null,("@now",now),("@status",failed?"Review required":"Public main-page scan completed"));
        if(!failed)await SqlStore.Save(c,"stock_action_feed_state",new FeedState{Id=1,UniverseHash=hash,LatestHandledDate=all.Where(a=>a.EffectiveDate<=today).Max(a=>a.EffectiveDate),ScannedAt=now,VisibleFrom=visible});
    }
    public static async Task Apply(MySqlConnection c,TickerIdentity t,CorporateAction a,DateTime now,DateTime dayStart)
    {
        now=new DateTime(now.Ticks-now.Ticks%TimeSpan.TicksPerSecond,DateTimeKind.Utc);
        if(a.EffectiveDate.Date>TimeZoneInfo.ConvertTimeFromUtc(now,TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).Date)throw new InvalidOperationException("Future actions cannot be applied");
        await using var tx=(MySqlTransaction)await c.BeginTransactionAsync();
        var exists=await SqlStore.Query<CorporateAction>(c,"SELECT * FROM stock_ticker_event WHERE stock_ticker_id=@id AND event_key=@key FOR UPDATE",tx,("@id",t.StockTickerId),("@key",a.EventKey));
        if(exists.Any(e=>e.Status=="Applied")){await tx.RollbackAsync();return;}
        using(var insert=new MySqlCommand(@"INSERT INTO stock_ticker_event(stock_ticker_id,event_key,effective_date,event_type,old_symbol,new_symbol,description,split_ratio,created_at,status) VALUES(@id,@key,@date,@type,@old,@new,@description,@ratio,@now,'Pending') ON DUPLICATE KEY UPDATE event_id=LAST_INSERT_ID(event_id)",c,tx))
        {
            foreach(var(k,v)in new (string,object?)[]{("@id",t.StockTickerId),("@key",a.EventKey),("@date",a.EffectiveDate),("@type",a.EventType),("@old",a.OldSymbol),("@new",a.NewSymbol),("@description",a.Description),("@ratio",a.SplitRatio),("@now",now)})insert.Parameters.AddWithValue(k,v??DBNull.Value);
            await insert.ExecuteNonQueryAsync();a.EventId=insert.LastInsertedId;
        }
        if(a.EventType=="Split")
        {
            if(a.SplitRatio is not >0)throw new InvalidOperationException("Split ratio must be positive");
            var rows=await SqlStore.Query<OhlcRow>(c,"SELECT * FROM stock_daily_ohlc WHERE stock_ticker_id=@id AND trading_date<@effective FOR UPDATE",tx,("@id",t.StockTickerId),("@effective",a.EffectiveDate));
            foreach(var row in rows)
            {
                var journals=await SqlStore.Query<PriceJournal>(c,"SELECT * FROM stock_split_price_adjustment WHERE stock_daily_ohlc_id=@id",tx,("@id",row.StockDailyOhlcId));
                if(journals.Any(j=>j.EventId==a.EventId))continue;
                var ownWrite=journals.Any(j=>j.WorkerUpdatedAt==row.UpdatedAt);
                var eligible=row.CreatedAt<dayStart&&(row.UpdatedAt<dayStart||ownWrite);
                if(eligible)
                {
                    var divisor=(decimal)a.SplitRatio.Value;
                    await SqlStore.Execute(c,"UPDATE stock_daily_ohlc SET open_price=@o,high_price=@h,low_price=@l,close_price=@p,updated_at=@now WHERE stock_daily_ohlc_id=@id",tx,("@o",decimal.Round(row.OpenPrice/divisor,8)),("@h",decimal.Round(row.HighPrice/divisor,8)),("@l",decimal.Round(row.LowPrice/divisor,8)),("@p",decimal.Round(row.ClosePrice/divisor,8)),("@now",now),("@id",row.StockDailyOhlcId));
                }
                await SqlStore.Save(c,"stock_split_price_adjustment",new PriceJournal{EventId=a.EventId,StockDailyOhlcId=row.StockDailyOhlcId,Status=eligible?"Adjusted":"SkippedProviderUpdatedToday",WorkerUpdatedAt=eligible?new DateTime(now.Ticks-now.Ticks%TimeSpan.TicksPerSecond,DateTimeKind.Utc):null},tx);
            }
        }
        else
        {
            var inbound=await SqlStore.Query<ForeignKeyRow>(c,"SELECT TABLE_NAME,CONSTRAINT_NAME FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA=DATABASE() AND REFERENCED_TABLE_NAME='stock_ticker'",tx);
            if(inbound.Count>0)throw new InvalidOperationException("Retirement blocked: remove inbound foreign keys first: "+string.Join(", ",inbound.Select(k=>k.TableName+"."+k.ConstraintName)));
            t.IsArchived=true;t.IsDelisting|=a.EventType=="Delisting";t.IsRename|=a.EventType=="Rename";t.IsMerger|=a.EventType=="Merger";
            t.Redirect=a.EventType=="Delisting"&&!t.IsMerger&&!t.IsRename?null:a.NewSymbol??t.Redirect;
            t.SuccessorName=a.EventType=="Merger"?a.Description.Split("was acquired by ").Last():t.SuccessorName;
            t.ArchivedAt??=now;t.EffectiveDate=a.EffectiveDate;
            if(a.EventType is "Delisting" or "Merger")t.TerminalEventDate=a.EffectiveDate;
            await SqlStore.Save(c,"stock_ticker_archived",t,tx);
            await SqlStore.Execute(c,"DELETE FROM stock_ticker WHERE stock_ticker_id=@id",tx,("@id",t.StockTickerId));
        }
        await SqlStore.Execute(c,"UPDATE stock_ticker_event SET status='Applied' WHERE event_id=@id",tx,("@id",a.EventId));
        await SqlStore.Execute(c,"INSERT INTO valuation_report_retry(report_id,next_attempt_at,attempts,reason) SELECT report_id,@now,0,'Corporate action changed share basis or listing status' FROM financial_report WHERE stock_ticker_id=@id ON DUPLICATE KEY UPDATE next_attempt_at=VALUES(next_attempt_at),reason=VALUES(reason)",tx,("@now",now),("@id",t.StockTickerId));
        await tx.CommitAsync();
    }
    public sealed class PriceJournal{public long EventId{get;set;}public long StockDailyOhlcId{get;set;}public string Status{get;set;}="";public DateTime? WorkerUpdatedAt{get;set;}}
    public sealed class ForeignKeyRow{public string TableName{get;set;}="";public string ConstraintName{get;set;}="";}
}
