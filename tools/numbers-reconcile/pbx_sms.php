<?php
/*
 * CLI helper for numbers-reconcile, run on a FusionPBX host as the web server user:
 *   php pbx_sms.php get|register|remove <10-digit number> [domain_name]
 * Uses the webtexting app's own Messaging login (WebtextingSecrets / AccelerateNetworks),
 * so no credential leaves the PBX. register points the number's inbound texts at the
 * domain's webtexting hook, exactly as app/webtexting/admin.php does. Prints one JSON line.
 */
if (php_sapi_name() !== 'cli') { exit(1); }
$_SERVER['DOCUMENT_ROOT'] = '/var/www/fusionpbx';
set_include_path('/var/www/fusionpbx');
require_once '/var/www/fusionpbx/resources/require.php';
require_once '/var/www/fusionpbx/app/webtexting/vendor/autoload.php';
require_once '/var/www/fusionpbx/app/webtexting/src/AccelerateNetworks.php';

[$_, $action, $number] = array_pad($argv, 3, '');
$domain = $argv[3] ?? '';
if (!preg_match('/^\d{10}$/', $number)) { echo json_encode(['ok' => false, 'error' => 'bad number']), "\n"; exit(2); }
try {
    switch ($action) {
    case 'get':
        $r = AccelerateNetworks::GetInboundSMSRouting($number);
        echo json_encode(['ok' => true, 'registration' => [
            'asDialed' => $r->asDialed ?? null, 'callbackUrl' => $r->callbackUrl ?? null,
            'registeredUpstream' => $r->registeredUpstream ?? null,
            'upstreamStatusDescription' => $r->upstreamStatusDescription ?? null]]), "\n";
        break;
    case 'register':
        if (!preg_match('/^[a-z0-9.-]+\.callpipe\.com$/', $domain)) { throw new Exception('bad domain'); }
        $url = "https://$domain/app/webtexting/inbound-hook.php?provider=accelerate-networks";
        // Older webtexting (sfo2) reads the inbound token from the web session, which a CLI run does not have.
        if (empty($_SESSION['webtexting']['acceleratenetworks_inbound_token']['text'])) {
            $row = (new database)->select("select default_setting_value from v_default_settings where default_setting_category in ('webtexting', 'sms') and default_setting_subcategory = 'acceleratenetworks_inbound_token' and default_setting_enabled::text = 'true' order by (default_setting_category = 'webtexting') desc limit 1", null, 'column');
            if (empty($row)) { throw new Exception('no acceleratenetworks_inbound_token default setting'); }
            $_SESSION['webtexting']['acceleratenetworks_inbound_token']['text'] = $row;
        }
        $r = AccelerateNetworks::RegisterInboundRouting($number, $url);
        echo json_encode(['ok' => true, 'callbackUrl' => $url, 'response' => $r]), "\n";
        break;
    case 'remove':
        $c = new GuzzleHttp\Client();
        $res = $c->request('POST', 'https://sms.callpipe.com/client/remove?asDialed=' . urlencode($number), [
            'headers' => ['Authorization' => 'Bearer ' . AccelerateNetworks::AccessToken()], 'http_errors' => false]);
        echo json_encode(['ok' => $res->getStatusCode() == 200, 'status' => $res->getStatusCode(),
                          'body' => substr($res->getBody()->getContents(), 0, 300)]), "\n";
        break;
    default:
        throw new Exception('unknown action');
    }
} catch (Throwable $e) {
    echo json_encode(['ok' => false, 'error' => substr($e->getMessage(), 0, 300)]), "\n";
    exit(3);
}
