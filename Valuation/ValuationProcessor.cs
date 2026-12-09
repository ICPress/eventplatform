using MySql.Data.MySqlClient;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using Platform.Valuation;
namespace EventPlatform.Valuation;
public sealed class ValuationProcessor
{
    public async Task<int> ProcessNewReportsAsync(MySqlConnection c)
    {
        using var acquire=new MySqlCommand("SELECT GET_LOCK(CONCAT(DATABASE(),':valuation-v4'),0)",c);
        if(Convert.ToInt32(await acquire.ExecuteScalarAsync())!=1)return 0;
        try
        {
            var repo=new FinancialRepository(c);var config=await repo.Configuration();
            var definitions=new StringBuilder("matched-funding-and-sector-fades-v4.8.2|");
            void Add<T>(IEnumerable<T> rows){foreach(var row in rows)foreach(var p in typeof(T).GetProperties().OrderBy(p=>p.Name))definitions.Append(p.Name).Append('=').Append(Convert.ToString(p.GetValue(row),CultureInfo.InvariantCulture)).Append('\u001f');}
            definitions.Append(config.Treasury20y.ToString("R",CultureInfo.InvariantCulture)).Append('|').Append(config.RiskPremium.ToString("R",CultureInfo.InvariantCulture));
            definitions.Append(config.FxEnabled).Append(config.FxMaximumGapDays);
            Add(await SqlStore.Query<CurrencyConfiguration>(c,"SELECT currency_code,enabled FROM valuation_currency_config ORDER BY currency_code"));
            Add(await SqlStore.Query<ModelDefinition>(c,"SELECT * FROM valuation_model ORDER BY model_id"));Add(await SqlStore.Query<ModelAssignment>(c,"SELECT * FROM valuation_model_assignment ORDER BY assignment_id"));Add(await SqlStore.Query<MetricAlias>(c,"SELECT * FROM valuation_metric_alias ORDER BY field_key,source_kind,alias_key,unit_code"));Add(await SqlStore.Query<SecurityBasis>(c,"SELECT * FROM valuation_security_basis ORDER BY stock_ticker_id"));Add(await SqlStore.Query<ReportBasis>(c,"SELECT * FROM valuation_report_basis ORDER BY report_id"));
            Add(await SqlStore.Query<PeerEdge>(c,"SELECT * FROM stock_ticker_peer ORDER BY stock_ticker_id,stock_ticker_id_peer_id"));Add(await SqlStore.Query<GroupMembership>(c,"SELECT * FROM stock_ticker_group_relation ORDER BY stock_ticker_id"));Add(await SqlStore.Query<PeerMembership>(c,"SELECT * FROM valuation_peer_group_member ORDER BY peer_group_id,stock_ticker_id"));
            Add(await SqlStore.Query<SymbolModelAssignment>(c,"SELECT * FROM valuation_symbol_model_assignment ORDER BY country_code,ticker_symbol"));
            var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definitions.ToString())));
            if(config.DefinitionFingerprint!=fingerprint)
            {
                await using var requeue=(MySqlTransaction)await c.BeginTransactionAsync();
                await SqlStore.Execute(c,"INSERT INTO valuation_report_retry(report_id,next_attempt_at,attempts,reason) SELECT report_id,@now,0,'Valuation definitions changed' FROM financial_report ON DUPLICATE KEY UPDATE next_attempt_at=VALUES(next_attempt_at),reason=VALUES(reason)",requeue,("@now",DateTime.UtcNow));
                await SqlStore.Execute(c,"UPDATE valuation_runtime_config SET definition_fingerprint=@hash WHERE id=1",requeue,("@hash",fingerprint));await requeue.CommitAsync();config.DefinitionFingerprint=fingerprint;
            }
            if(!config.LastPriceScanAt.HasValue||(DateTime.UtcNow-config.LastPriceScanAt.Value).TotalSeconds>config.PriceRefreshSeconds)
            {
                var prices=await SqlStore.Query<PriceCheckpoint>(c,"SELECT d.stock_ticker_id,d.trading_date,d.close_price FROM stock_daily_ohlc d JOIN (SELECT stock_ticker_id,MAX(trading_date) trading_date FROM stock_daily_ohlc WHERE trading_date<=UTC_DATE() GROUP BY stock_ticker_id) p USING(stock_ticker_id,trading_date)");
                var checkpoints=await SqlStore.Query<PriceCheckpoint>(c,"SELECT * FROM valuation_price_checkpoint");
                foreach(var price in prices)
                {
                    var old=checkpoints.FirstOrDefault(p=>p.StockTickerId==price.StockTickerId);
                    if(old is not null&&old.TradingDate==price.TradingDate&&old.ClosePrice==price.ClosePrice)continue;
                    await using var priceTx=(MySqlTransaction)await c.BeginTransactionAsync();
                    await SqlStore.Execute(c,"INSERT INTO valuation_report_retry(report_id,next_attempt_at,attempts,reason) SELECT report_id,@now,0,'OHLC market basis changed' FROM financial_report WHERE stock_ticker_id=@id ON DUPLICATE KEY UPDATE next_attempt_at=VALUES(next_attempt_at),reason=VALUES(reason)",priceTx,("@now",DateTime.UtcNow),("@id",price.StockTickerId));await SqlStore.Save(c,"valuation_price_checkpoint",price,priceTx);await priceTx.CommitAsync();
                }
                await SqlStore.Execute(c,"UPDATE valuation_runtime_config SET last_price_scan_at=@now WHERE id=1",null,("@now",DateTime.UtcNow));
            }
            var fresh=await SqlStore.Query<FinancialReport>(c,"SELECT * FROM financial_report WHERE report_id>@id ORDER BY report_id LIMIT @n",null,("@id",config.LatestProcessedReportId),("@n",config.ReportBatchSize));
            var retries=await SqlStore.Query<FinancialReport>(c,"SELECT r.* FROM valuation_report_retry q JOIN financial_report r USING(report_id) WHERE q.next_attempt_at<=UTC_TIMESTAMP() AND r.report_id<=@id ORDER BY q.next_attempt_at,r.period_end_date DESC,r.filed_date DESC,r.report_id DESC LIMIT @n",null,("@id",config.LatestProcessedReportId),("@n",config.ReportBatchSize));
            int count=0;
            foreach(var report in fresh.Concat(retries).DistinctBy(r=>r.ReportId))
            {
                if(report.FiledDate.Date>DateTime.UtcNow.Date)break;
                // Persist a retry disposition before advancing the cursor if metrics have not arrived yet.
                var ticker=await repo.Ticker(report.StockTickerId);if(ticker is null)throw new InvalidOperationException("Report identity absent from active and archived catalogs: "+report.ReportId);
                var peers=await repo.PeerIds(ticker.StockTickerId);var model=await repo.Model(ticker,peers);
                var basis=ticker.TerminalEventDate??DateTime.UtcNow.Date;
                var inputs=await repo.Inputs(ticker,report,model,config,basis);
                var peerInputs=new List<ValuationInputs>();var peerResults=new List<ValuationCalculation>();var links=new List<ValuationPeer>();
                foreach(var id in peers)
                {
                    var pt=await repo.Ticker(id);if(pt is null)continue;
                    var pr=(await repo.Reports(id)).Where(r=>r.FiledDate<=report.FiledDate&&r.PeriodEndDate<=report.PeriodEndDate&&(report.PeriodEndDate-r.PeriodEndDate).TotalDays<=460).OrderByDescending(r=>r.PeriodEndDate).ThenByDescending(r=>r.FiledDate).FirstOrDefault();
                    links.Add(new(){ReportId=report.ReportId,PeerStockTickerId=id,PeerReportId=pr?.ReportId});
                    if(pr is not null&&id!=ticker.StockTickerId)
                    {
                        var px=await repo.Inputs(pt,pr,model,config,pt.TerminalEventDate??basis);peerInputs.Add(px);
                        peerResults.Add(new ValuationEngine().Calculate(pt,pr,px,model,[],pt.TerminalEventDate??basis));
                    }
                }
                var result=new ValuationEngine().Calculate(ticker,report,inputs,model,peerInputs,basis);result.Peers=links;result.PeerCalculations=peerResults;
                // Materialise comparison-only replacements as of the selected report. These never
                // enter peerInputs or ticker_valuation_peer, so formula/scenario cohorts stay intact.
                await PrepareComparisonPeers(repo,ticker,report,model,config,basis,peerResults,result);
                if(repo.InputIssues.TryGetValue(report.ReportId,out var inputIssues))result.Issues.AddRange(inputIssues);
                var coverage=(await SqlStore.Query<ActionCoverage>(c,"SELECT * FROM stock_action_coverage WHERE stock_ticker_id=@id",null,("@id",ticker.StockTickerId))).FirstOrDefault();
                if(coverage is null||!coverage.IsComplete||coverage.CheckedThrough.Date<basis.Date)
                {
                    result.Issues.Add(new(){ReportId=report.ReportId,IssueKey="action_history_coverage",Description=coverage?.Description??"Corporate action history has not yet been checked."});
                    if(config.RequireCompleteActionHistory){result.Snapshot.BaseValue=null;result.Snapshot.UnitValue=null;result.Snapshot.MidpointValue=null;result.Snapshot.OverallStatus="Pending action history";}
                }
                if(!inputs.CurrentReportComplete){result.Snapshot.MidpointValue=null;result.Snapshot.OverallStatus="Data incomplete";result.Issues.Add(new(){ReportId=report.ReportId,IssueKey="incomplete_report",Description="The selected report lacks complete current observations; a durable retry is scheduled even when a prior annual anchor supports provisional values."});}
                var store=new ValuationStore(c);await store.Decorate(result,model,peerInputs);
                await using var tx=(MySqlTransaction)await c.BeginTransactionAsync();
                await store.Save(result,tx);
                if(result.Snapshot.MidpointValue is null||!inputs.CurrentReportComplete)await SqlStore.Execute(c,"INSERT INTO valuation_report_retry(report_id,next_attempt_at,attempts,reason) VALUES(@id,@next,1,@reason) ON DUPLICATE KEY UPDATE next_attempt_at=VALUES(next_attempt_at),attempts=attempts+1,reason=VALUES(reason)",tx,("@id",report.ReportId),("@next",DateTime.UtcNow.AddHours(6)),("@reason",result.Snapshot.OverallStatus));
                else await SqlStore.Execute(c,"DELETE FROM valuation_report_retry WHERE report_id=@id",tx,("@id",report.ReportId));
                if(report.ReportId>config.LatestProcessedReportId){await SqlStore.Execute(c,"UPDATE valuation_runtime_config SET latest_processed_report_id=@id,last_completed_at=@now WHERE id=1",tx,("@id",report.ReportId),("@now",DateTime.UtcNow));config.LatestProcessedReportId=report.ReportId;}
                await tx.CommitAsync();count++;
            }
            return count;
        }
        finally{using var release=new MySqlCommand("SELECT RELEASE_LOCK(CONCAT(DATABASE(),':valuation-v4'))",c);await release.ExecuteScalarAsync();}
    }
    public static async Task PrepareComparisonPeers(FinancialRepository repo,TickerIdentity ticker,FinancialReport report,ModelDefinition model,RuntimeConfiguration config,DateTime basis,List<ValuationCalculation> results,ValuationCalculation focus)
    {
        if(focus.Ratios.All(r=>r.Value is null)||ComparisonPeerSelector.Select(focus,results).Count>=3)return;
        var seen=results.Select(p=>p.Snapshot.StockTickerId).ToHashSet();
        foreach(var peer in await repo.ComparisonCandidates(ticker.StockTickerId))
        {
            if(!seen.Add(peer.StockTickerId))continue;
            var pr=(await repo.Reports(peer.StockTickerId)).Where(r=>r.FiledDate<=report.FiledDate&&r.PeriodEndDate<=report.PeriodEndDate&&(report.PeriodEndDate-r.PeriodEndDate).TotalDays<=460)
                .OrderByDescending(r=>r.PeriodEndDate).ThenByDescending(r=>r.FiledDate).ThenByDescending(r=>r.ReportId).FirstOrDefault();
            if(pr is null)continue;
            var px=await repo.Inputs(peer,pr,model,config,peer.TerminalEventDate??basis);
            results.Add(new ValuationEngine().Calculate(peer,pr,px,model,[],peer.TerminalEventDate??basis));
            if(ComparisonPeerSelector.Select(focus,results).Count>=3)break;
        }
    }
}
