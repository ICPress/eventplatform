using MySql.Data.MySqlClient;
using Platform.Valuation;
namespace EventPlatform.Valuation;
public static class ReleaseMigration
{
    public sealed class ObjectRow { public string Name {get;set;}=""; }
    public static async Task Prepare(MySqlConnection c)
    {
        // Metadata-only retirement: preserve all report, price and other historical rows.
        var keys=await SqlStore.Query<EventPlatform.CorporateActions.CorporateActionProcessor.ForeignKeyRow>(c,"SELECT TABLE_NAME,CONSTRAINT_NAME FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA=DATABASE() AND REFERENCED_TABLE_NAME='stock_ticker'");
        foreach(var k in keys)await SqlStore.Execute(c,$"ALTER TABLE `{k.TableName.Replace("`","``")}` DROP FOREIGN KEY `{k.ConstraintName.Replace("`","``")}`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `ticker_peer_valuation_formula_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `ticker_peer_valuation_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_forecast_input_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_legacy_snapshot_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_model_period_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_model_raw_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_model_route_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_model_unit_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_peer_member_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_peer_report_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_report_input_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_sector_payload_view`");
        await SqlStore.Execute(c,"DROP VIEW IF EXISTS `valuation_sector_result_view`");
        await SqlStore.Execute(c,"DROP FUNCTION IF EXISTS `valuation_bank_value`");
        await SqlStore.Execute(c,"DROP FUNCTION IF EXISTS `valuation_dcf_factor`");
        await SqlStore.Execute(c,"DROP FUNCTION IF EXISTS `valuation_json_number`");
        await SqlStore.Execute(c,"DROP FUNCTION IF EXISTS `valuation_sector_evaluate`");
        await SqlStore.Execute(c,"DROP FUNCTION IF EXISTS `valuation_sector_owner`");
        await SqlStore.Execute(c,"DROP FUNCTION IF EXISTS `valuation_sector_support`");
        await SqlStore.Execute(c,"DROP PROCEDURE IF EXISTS `refresh_ticker_peer_valuation`");
        await SqlStore.Execute(c,"DROP PROCEDURE IF EXISTS `valuation_seed_model_profiles`");
        await SqlStore.Execute(c,"DROP PROCEDURE IF EXISTS `valuation_seed_special_routes`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_model_profile_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_model_profile_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_model_profile_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_peer_model_override_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_peer_model_override_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_peer_model_override_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_security_basis_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_security_basis_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_security_basis_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_ticker_model_override_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_ticker_model_override_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `sector_dirty_ticker_model_override_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_metric_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_metric_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_metric_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_metric_value_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_metric_value_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_metric_value_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_report_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_report_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_financial_report_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_daily_ohlc_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_daily_ohlc_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_daily_ohlc_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_group_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_group_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_group_relation_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_group_relation_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_group_relation_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_group_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_peer_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_peer_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_stock_ticker_peer_update`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_valuation_config_delete`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_valuation_config_insert`");
        await SqlStore.Execute(c,"DROP TRIGGER IF EXISTS `valuation_dirty_valuation_config_update`");
        var old=await SqlStore.Query<ObjectRow>(c,"SELECT column_name name FROM information_schema.columns WHERE table_schema=DATABASE() AND table_name='ticker_peer_valuation' AND column_name='model_input'");
        if(old.Count>0)await SqlStore.Execute(c,"RENAME TABLE ticker_peer_valuation TO ticker_peer_valuation_v3_archive");
    }
}
