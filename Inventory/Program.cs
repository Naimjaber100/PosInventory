namespace Inventory
{
    internal static class Program
    {
        // appsettings.json may have // comments (e.g. a second connection string switched off) and trailing commas
        private static readonly System.Text.Json.JsonDocumentOptions JsonOptions =
            new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };

        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            // Load connection string from appsettings.json (simple JSON read to avoid adding package refs)
            try
            {
                var path = System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json");
                if (System.IO.File.Exists(path))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path), JsonOptions);
                    if (doc.RootElement.TryGetProperty("ConnectionStrings", out var csSection) &&
                        csSection.TryGetProperty("DefaultConnection", out var defaultConn))
                    {
                        AppConfig.ConnectionString = defaultConn.GetString();
                    }
                    AppConfig.Scale = ScaleBarcodeSettings.Read(doc.RootElement);
                    AppConfig.OpenAi = Ai.OpenAiSettings.Read(doc.RootElement);
                    AppConfig.Backup = BackupSettings.Read(doc.RootElement);
                    BanknoteSettings.Current = BanknoteSettings.Read(doc.RootElement);   // note buttons of the payment screen
                    AppConfig.CustomerDisplay = CustomerDisplaySettings.Read(doc.RootElement);   // customer's screen of this POS station
                    Printing.ReceiptSettings.FromConfig = Printing.ReceiptSettings.Read(doc.RootElement);   // receipt printer of this POS station
                }

                // Secrets (the OpenAI key) go in appsettings.local.json: git ignores it, so it is never committed
                var localPath = System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.local.json");
                if (System.IO.File.Exists(localPath))
                {
                    using var local = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(localPath), JsonOptions);
                    if (local.RootElement.TryGetProperty("OpenAI", out _))
                    {
                        var fromLocal = Ai.OpenAiSettings.Read(local.RootElement);
                        if (!string.IsNullOrWhiteSpace(fromLocal.ApiKey)) AppConfig.OpenAi.ApiKey = fromLocal.ApiKey;
                        if (local.RootElement.GetProperty("OpenAI").TryGetProperty("Model", out _)) AppConfig.OpenAi.Model = fromLocal.Model;
                    }
                }
            }
            catch
            {
                // ignore parse errors; ConnectionString will remain null
            }

            ApplicationConfiguration.Initialize();

            if (!CheckLicense()) return;

            // Online sync in the background while the program is open, when appsettings.json "Sync:Enabled" is true
            SyncBackground.Start();
            try
            {
                // Login, then the user's main window: back office for a Manager, cashier for a User.
                // Closing it (or Log out) comes back to the login screen; the app exits from there.
                while (true)
                {
                    using (var login = new LoginForm())
                    {
                        if (login.ShowDialog() != DialogResult.OK) return;
                    }

                    Application.Run(AppSession.IsManager ? new Form1() : new CashierForm());
                    foreach (var left in Application.OpenForms.Cast<Form>().ToList()) left.Dispose();   // nothing stays open behind the login
                    AppSession.SignOut();
                }
            }
            finally
            {
                SyncBackground.Stop();
            }
        }

        // Each PC needs its own license (Licensing/LicenseManager): none, another PC's, or expired = the activation
        // window, and the program closes unless a valid one is entered. The last 15 days, a reminder offers to renew.
        private static bool CheckLicense()
        {
            var license = Licensing.LicenseManager.Check();
            if (!license.IsValid)
            {
                using var form = new Licensing.LicenseForm(license);
                return form.ShowDialog() == DialogResult.OK;
            }

            if (license.DaysLeft <= 15 &&
                MessageBox.Show($"The license of this PC ends on {license.Expires:yyyy-MM-dd} ({license.DaysLeft} day(s) left).\n\n" +
                                "Enter a new license key now?", "License", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                using var form = new Licensing.LicenseForm(license);
                form.ShowDialog();
            }
            return true;
        }
    }
}