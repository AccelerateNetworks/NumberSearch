namespace NumberSearch.Mvc.Models
{
    public class MvcConfiguration
    {
        public string PComNetUsername { get; set; } = string.Empty;
        public string PComNetPassword { get; set; } = string.Empty;
        public string BulkVSAPIKEY { get; set; } = string.Empty;
        public string BulkVSAPISecret { get; set; } = string.Empty;
        public string BulkVSUsername { get; set; } = string.Empty;
        public string BulkVSPassword { get; set; } = string.Empty;
        public string Postgresql { get; set; } = string.Empty;
        public string PostgresqlProd { get; set; } = string.Empty;
        public string SmtpUsername { get; set; } = string.Empty;
        public string SmtpPassword { get; set; } = string.Empty;
        public string MicrosoftClientId { get; set; } = string.Empty;
        public string MicrosoftClientSecret { get; set; } = string.Empty;
        public string InvoiceNinjaToken { get; set; } = string.Empty;
        public string EmailOrders { get; set; } = string.Empty;
        public string EmailDan { get; set; } = string.Empty;
        public string EmailTom { get; set; } = string.Empty;
        public string EmailSupport { get; set; } = string.Empty;
        public string AzureStorageAccount { get; set; } = string.Empty;
        public string TeleDynamicsUsername { get; set; } = string.Empty;
        public string TeleDynamicsPassword { get; set; } = string.Empty;
        public string CallWithUsAPIKEY { get; set; } = string.Empty;
        public string FusionPBXUsername { get; set; } = string.Empty;
        public string FusionPBXPassword { get; set; } = string.Empty;
        public string TwilioUsername { get; set; } = string.Empty;
        public string TwilioPassword { get; set; } = string.Empty;
        public string FusionPBXConnectionString { get; set;} = string.Empty;
        public string FCCAPIToken { get; set; } = string.Empty;
        public string FCCUsername { get; set; } = string.Empty;
        public string PortControlUsername { get; set; } = string.Empty;
        public string PortControlPassword { get; set; } = string.Empty;
        public string PortControlClientId { get; set; } = string.Empty;
        public string PortControlClientSecret { get; set; } = string.Empty;
        public string SearchToken { get; set; } = string.Empty;
        public string BlockedEmails { get; set; } = string.Empty;
        public string BlockedPhoneNumbers { get; set; } = string.Empty;
        // Microsoft Clarity project ID. Blank turns Clarity off.
        public string ClarityProjectId { get; set; } = string.Empty;

    }
}
