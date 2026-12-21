using System.ComponentModel;
using System.Globalization;
using Inventory.Models;
using Inventory.Printing;
using Inventory.Repositories;
using Inventory.Validation;

namespace Inventory
{
    // Cashier (point of sale) screen.
    // Left: invoice lines, barcode box, keypad, line functions, discount, totals, Pay / Hold / Recall / Void.
    // Right: last scanned item / change due, and the quick buttons for items without a barcode
    //        (set up in the back office: Item > POS buttons). Type a quantity or weight first, then tap.
    //        With groups (Salads, Drinks...) a row of group tabs shows above; tap a group, then the item.
    //        Without groups all buttons show on one page.
    //
    // Return (F4): the screen turns red, the scanned items come back, REFUND (F12) saves a return invoice (R-...).
    //
    // Unpaid (F3): the sale goes on a customer's account (existing, or new with name and phone); a manager approves it.
    //
    // Promotions (back office: Item > Promotions) apply by themselves while the items are scanned: a line's discount
    // shows in Disc. with the promotion's name next to the item, an invoice promotion shows under the total.
    // Not on a return, and not on a line with a discount typed by the cashier (F5).
    //
    // Scans and searches look in the item list kept in memory (PosItemCache) and go to the database only for
    // an item that is not there. The database tells the list at once when a price or an item changes (LISTEN / NOTIFY).
    //
    // Keys: F1 barcode box, F2 qty, F3 unpaid sale, F4 return, F5 line discount, F6 invoice discount, F7 sales list, F8 hold, F9 recall,
    //       F10 void sale, F12 pay, +/- quantity, Del delete line, Up/Down choose line, Esc clear box.
    public partial class CashierForm : Form
    {
        private static readonly Color Accent = Color.FromArgb(34, 139, 117);
        private static readonly Color Dark = Color.FromArgb(22, 32, 43);
        private const int GroupColumns = 4;
        private const int GroupButtonHeight = 52;

        private readonly SaleRepository _saleRepository = new();
        private readonly QuickButtonRepository _quickButtonRepository = new();
        private readonly BindingList<PosLine> _lines = new();
        private List<QuickGroupModel> _quickGroups = new();     // the group tabs ("Other" = no group); empty = one page
        private List<QuickButtonModel> _quickButtons = new();
        private int _quickGroupId = -1;                           // the open tab (-1 = none yet: open the first one)
        private int _quickColumns = QuickButtonStyle.DefaultColumns;
        private CurrencySet _currencies = CurrencySet.Default;   // primary currency, the second one and the rates
        private VatSettings _vat = VatSettings.Off;               // TVA (Settings > Company), read with the currencies
        private readonly PromotionRepository _promotionRepository = new();
        private List<PromotionModel> _promotions = new();        // the promotions running today
        private DateTime _promotionsLoadedAt;
        private decimal _promoDiscount;    // what an invoice promotion takes off the total (on top of the typed discount)
        private string? _promoName;
        private bool _applyingPromotions;
        private readonly Label _promoLabel;
        private readonly ToolTip _promoTip = new();
        private int? _heldSaleId;          // the recalled held sale this screen is finishing
        private TextBox _entry;            // where the keypad types (barcode box or discount box)
        private bool _returnMode;          // Return (F4): the scanned items come back and are refunded
        private UserModel? _returnApprover;  // the Manager who opened the return (password asked at Return)
        private Button _payButton = null!, _quickCashButton = null!, _unpaidButton = null!, _returnButton = null!, _holdButton = null!, _recallButton = null!;
        private static readonly Color ReturnRed = Color.FromArgb(192, 57, 43);
        private static readonly Color UnpaidOrange = Color.FromArgb(214, 126, 28);
        private ICustomerDisplay? _display;   // the customer's screen or pole display (null: none)

        public CashierForm()
        {
            InitializeComponent();
            _entry = scanBox;
            BuildButtons();

            // Invoice promotion: beside the total in the second currency (the captions get the room for "Promo −1,250,000")
            totalsTable.ColumnStyles[0].Width = 150F;
            _promoLabel = new Label
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold),
                ForeColor = Accent,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
            };
            totalsTable.Controls.Add(_promoLabel, 0, 3);
            // After the new size is laid out (the buttons have their sizes), fit the fonts of the left side
            bottomTable.Resize += (_, _) => { if (IsHandleCreated) BeginInvoke(FitLeftSide); };
            Shown += (_, _) => FitLeftSide();
            // The number columns of the grid always show their amounts whole; the item name takes what is left
            linesGrid.Resize += (_, _) => FitGridColumns();
            _lines.ListChanged += (_, _) => { if (IsHandleCreated) BeginInvoke(FitGridColumns); };
            // "4 x 65,000 = 260,000" shrinks its font instead of being cut
            lastItemPrice.TextChanged += (_, _) => FitFont(lastItemPrice, lastItemPrice.Text, lastItemPrice.ClientSize.Width - 4, lastItemPrice.ClientSize.Height);
            lastItemPrice.Resize += (_, _) => FitFont(lastItemPrice, lastItemPrice.Text, lastItemPrice.ClientSize.Width - 4, lastItemPrice.ClientSize.Height);

            // The grid is bound first: it must know a new line before the promotions change it
            linesGrid.DataSource = _lines;
            linesGrid.CellFormatting += linesGrid_CellFormatting;
            FormClosed += CashierForm_FormClosed;
            _lines.ListChanged += (_, _) =>
            {
                if (_applyingPromotions) return;
                ApplyPromotions();
                UpdateTotals();
            };
            UpdateTotals();
        }

        #region Start

        private async void CashierForm_Load(object? sender, EventArgs e)
        {
            _display = CustomerDisplays.Open(_lines);
            clockTimer.Start();
            clockTimer_Tick(null, EventArgs.Empty);
            try
            {
                storeLabel.Text = await new CompanyRepository().GetNameAsync();
            }
            catch (Exception ex)
            {
                ShowStatus("Could not connect to the database: " + ex.Message, Color.Salmon);
            }
            // The cashier's shift: open since an earlier login, else opened now; it runs until a manager ends it
            try { await new ShiftRepository().CurrentAsync(AppConfig.CurrentUserId); }
            catch (Exception ex) { ShowStatus("Could not open the shift: " + ex.Message, Color.Salmon); }
            await LoadQuickButtonsAsync();
            await LoadVoiceSettingAsync();
            UpdateInfo();
            UpdateTotals();
            await LoadCurrenciesAsync();
            await LoadPromotionsAsync();
            try { await ReceiptSettings.LoadAsync(); }
            catch { /* no receipt settings: sales still work, nothing prints */ }
            await LoadItemListAsync();
        }

        #region Item list in memory

        // Scans and name searches look in the item list in memory first (PosItemCache), the database only when
        // an item is not there. Until the list is loaded every search goes to the database, as before.
        // A change of price or item is pushed by the database (LISTEN / NOTIFY) and read at once; the timer is
        // only the safety net for a notification lost while the network was down. A sale reads nothing.
        private readonly PosItemCache _items = PosItemCache.Shared;
        private System.Windows.Forms.Timer? _itemsTimer;
        private static readonly TimeSpan ItemsRefreshAge = TimeSpan.FromMinutes(5);

        private async Task LoadItemListAsync()
        {
            try
            {
                var wasLoaded = _items.IsLoaded;
                var started = DateTime.Now;
                await _items.LoadAsync();
                if (!wasLoaded && statusLabel.Text == "Ready")
                    ShowStatus($"Ready  ·  {_items.Count:#,0} items in memory for fast scanning ({(DateTime.Now - started).TotalSeconds:0.0} s)", Color.Gainsboro);
                else await RefreshItemListAsync();
            }
            catch (Exception ex)
            {
                ShowStatus("Item list not in memory (scans ask the database): " + (ex is Npgsql.PostgresException pg ? pg.MessageText : ex.Message), Color.Khaki);
            }

            if (_items.IsLoaded) _items.StartListening();

            // Every few minutes as well (only when the screen is not saving a sale)
            _itemsTimer ??= new System.Windows.Forms.Timer { Interval = (int)ItemsRefreshAge.TotalMilliseconds };
            _itemsTimer.Tick -= itemsTimer_Tick;
            _itemsTimer.Tick += itemsTimer_Tick;
            _itemsTimer.Start();
        }

        private async void itemsTimer_Tick(object? sender, EventArgs e)
        {
            if (_saving) return;
            await RefreshItemListAsync();
        }

        // Quiet: a failed refresh keeps the list as it is, the next one tries again
        private async Task RefreshItemListAsync()
        {
            try
            {
                if (!_items.IsLoaded) await _items.LoadAsync();
                else await _items.RefreshAsync();
                if (_items.IsLoaded) _items.StartListening();   // the first load failed earlier: listen now
            }
            catch { /* the database is not reachable now: scans still use the list in memory */ }
        }

        private void CashierForm_FormClosed(object? sender, FormClosedEventArgs e)
        {
            _itemsTimer?.Dispose();
            _display?.Close();
            _voiceLimit.Dispose();
            _recorder.Dispose();
        }

        #endregion

        #region Receipt printing

        private int? _lastSaleId;   // the last sale / return saved here, for Reprint (Ctrl+P)
        private bool _noPrinterShown;

        // Prints in the background right after the sale; a problem only shows in the status line (the sale is saved)
        private async void PrintReceipt(int saleId, bool reprint = false)
        {
            _lastSaleId = saleId;
            var settings = ReceiptSettings.Current;
            if (!reprint) OpenDrawer(settings);   // every invoice, even when the receipt does not print
            if (!reprint && (settings == null || !settings.Enabled || !settings.PrintAfterSale)) return;   // off on this station: nothing to say
            if (!reprint && settings is { HasPrinter: false })
            {
                if (_noPrinterShown) return;   // say it once, not after every sale
                _noPrinterShown = true;
            }

            var problem = await ReceiptPrinter.PrintSaleAsync(saleId, _currencies);
            if (problem != null) ShowStatus(problem + "  ·  Ctrl+P to print it again", Color.Khaki);
            else if (reprint) ShowStatus("Receipt printed again.", Color.Gainsboro);
        }

        // The cash drawer is plugged into the receipt printer: it opens on the printer's command, sent on its own
        // (not with the receipt), so it opens also when printing is off (ReceiptPrinter Enabled / PrintAfterSale false).
        // Off with "OpenDrawer": false. A problem only shows in the status line.
        private async void OpenDrawer(ReceiptSettings? settings)
        {
            var printer = settings?.PrinterName.Trim();
            if (settings is not { OpenDrawer: true } || string.IsNullOrEmpty(printer)) return;
            try
            {
                await Task.Run(() => EscPosPrinter.OpenDrawer(printer));
            }
            catch (Exception ex)
            {
                ShowStatus("The cash drawer did not open: " + ex.Message, Color.Khaki);
            }
        }

        private void ReprintLast()
        {
            if (_lastSaleId is not int id) { ShowStatus("No receipt to print yet: finish a sale first (or use Sales F7).", Color.Khaki); return; }
            PrintReceipt(id, reprint: true);
            FocusScan();
        }

        #endregion

        private void CashierForm_Shown(object? sender, EventArgs e) => FocusScan();

        private void clockTimer_Tick(object? sender, EventArgs e) =>
            clockLabel.Text = DateTime.Now.ToString("ddd dd/MM/yyyy  HH:mm");

        private void UpdateInfo()
        {
            var held = _heldSaleId.HasValue ? $"   ·   Recalled held sale #{_heldSaleId}" : string.Empty;
            var mode = _returnMode ? "RETURN   ·   " : string.Empty;
            var rate = _currencies.SecondRateText.Length > 0 ? $"   ·   {_currencies.SecondRateText}" : string.Empty;
            var shift = ShiftRepository.LastShiftId is int id ? $"   ·   Shift #{id}" : string.Empty;
            infoLabel.Text = $"{mode}Cashier: {AppSession.UserName}{shift}{rate}{held}";
        }

        /// <summary>(Re)loads the currencies and rates. Also called when they are changed in Settings.</summary>
        public async Task LoadCurrenciesAsync()
        {
            try
            {
                _currencies = await new CurrencyRepository().GetSetAsync();
            }
            catch (Exception ex)
            {
                ShowStatus("Could not load the currencies: " + ex.Message, Color.Salmon);
                return;
            }
            _vat = await VatSettings.LoadAsync();
            UpdateInfo();
            UpdateTotals();
            if (_currencies.SecondRateMissing)
                ShowStatus($"No exchange rate for {_currencies.Second!.Code} - sales cannot be saved. Set it in Settings > Currencies.", Color.Salmon);
        }

        #region Promotions

        private static readonly TimeSpan PromotionsAge = TimeSpan.FromMinutes(5);

        /// <summary>
        /// (Re)loads the promotions running today. Also called when they are changed in the back office.
        /// betweenSales: the quiet reload after a sale (a promotion that starts or ends, a new item in a category);
        /// it never changes a sale that is on the screen.
        /// </summary>
        public async Task LoadPromotionsAsync(bool betweenSales = false)
        {
            List<PromotionModel> promotions;
            try
            {
                _promotionsLoadedAt = DateTime.Now;
                promotions = (await _promotionRepository.GetActiveAsync()).ToList();
            }
            catch (Exception ex)
            {
                if (!betweenSales) ShowStatus("Could not load the promotions: " + (ex is Npgsql.PostgresException pg ? pg.MessageText : ex.Message), Color.Salmon);
                return;
            }
            if (IsDisposed || (betweenSales && _lines.Count > 0)) return;
            _promotions = promotions;
            ApplyPromotions();
            UpdateTotals();
        }

        // Works out the promotions again for the lines on the screen (after every change of a line)
        private void ApplyPromotions()
        {
            if (_applyingPromotions) return;
            try
            {
                _applyingPromotions = true;
                var result = _returnMode || _promotions.Count == 0 || _lines.Count == 0
                    ? null
                    : PromotionEngine.Apply(_lines, _promotions, _currencies.Primary.Decimals);
                for (var i = 0; i < _lines.Count; i++)
                {
                    _lines[i].PromoName = result?.LineNames[i];
                    _lines[i].PromoDiscount = result?.LineDiscounts[i] ?? 0;
                }
                _promoDiscount = result?.InvoiceDiscount ?? 0;
                _promoName = result?.InvoiceName;
            }
            finally
            {
                _applyingPromotions = false;
            }
            linesGrid.Invalidate();
        }

        // The promotion's name next to the item, its discount in green
        private void linesGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _lines.Count || e.CellStyle == null) return;
            var line = _lines[e.RowIndex];
            if (line.PromoDiscount <= 0) return;
            switch (linesGrid.Columns[e.ColumnIndex].DataPropertyName)
            {
                case nameof(PosLine.ItemName):
                    e.Value = $"{line.ItemName}   ·   {line.PromoName}";
                    e.FormattingApplied = true;
                    break;
                case nameof(PosLine.TotalDiscount):
                    e.CellStyle.ForeColor = Accent;
                    break;
            }
        }

        #endregion

        // Keypad, line functions and actions: built here so they all share one look
        private void BuildButtons()
        {
            string[,] keys = { { "7", "8", "9", "⌫" }, { "4", "5", "6", "C" }, { "1", "2", "3", "Enter" }, { "0", "00", ".", "*" } };
            for (var r = 0; r < 4; r++)
                for (var c = 0; c < 4; c++)
                {
                    var key = keys[r, c];
                    var isDigit = char.IsDigit(key[0]) || key == ".";
                    var button = MakeButton(key, isDigit ? 20F : 14F, (_, _) => KeypadPressed(key));
                    if (key == "Enter") { button.BackColor = Dark; button.ForeColor = Color.White; }
                    if (key == "C") button.ForeColor = Color.Firebrick;
                    keypadTable.Controls.Add(button, c, r);
                }

            (string Text, EventHandler Click)[] functions =
            {
                ("Qty  (F2)", (_, _) => SetQuantity()),
                ("Return  (F4)", (_, _) => ToggleReturnMode()),
                ("Line disc.  (F5)", (_, _) => SetLineDiscount()),
                ("+1", (_, _) => ChangeQuantity(+1)),
                ("−1", (_, _) => ChangeQuantity(-1)),
                ("Delete line  (Del)", (_, _) => DeleteSelectedLine()),
            };
            for (var i = 0; i < functions.Length; i++)
            {
                var button = MakeButton(functions[i].Text, 11F, functions[i].Click);
                if (i == functions.Length - 1) button.ForeColor = Color.Firebrick;
                if (i == 1) { _returnButton = button; button.ForeColor = ReturnRed; }
                functionTable.Controls.Add(button, 0, i);
            }

            _holdButton = MakeButton("Hold  (F8)", 11F, async (_, _) => await HoldAsync());
            _recallButton = MakeButton("Recall  (F9)", 11F, async (_, _) => await RecallAsync());
            actionsTable.Controls.Add(_holdButton, 0, 0);
            actionsTable.Controls.Add(_recallButton, 1, 0);
            var voidButton = MakeButton("Void sale  (F10)", 11F, (_, _) => VoidSale());
            voidButton.ForeColor = Color.Firebrick;
            actionsTable.Controls.Add(voidButton, 2, 0);

            // Sales (top bar, F7): this cashier's invoices with total sales and profit
            var salesButton = new Button
            {
                Text = "Sales  (F7)",
                Dock = DockStyle.Right,
                Width = 120,
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Color.FromArgb(34, 139, 117),
                TabStop = false,
                UseVisualStyleBackColor = false,
            };
            salesButton.FlatAppearance.BorderSize = 0;
            salesButton.Click += (_, _) => ShowSales();
            topBar.Controls.Add(salesButton);

            // Voice order (top bar, Ctrl+M): say the items; shown only when the back office turns it on
            _voiceButton = new Button
            {
                Text = "🎤 Voice",
                Dock = DockStyle.Right,
                Width = 120,
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = VoiceBlue,
                TabStop = false,
                UseVisualStyleBackColor = false,
                Visible = false,
            };
            _voiceButton.FlatAppearance.BorderSize = 0;
            _voiceButton.Click += async (_, _) => await VoiceAsync();
            topBar.Controls.Add(_voiceButton);
            _voiceLimit.Tick += async (_, _) => { if (_recorder.IsRecording) await VoiceAsync(); };   // stops by itself

            // Customer pays (top bar): a customer pays for unpaid sales; the oldest invoices are settled first
            var customerPayButton = new Button
            {
                Text = "Customer pays",
                Dock = DockStyle.Right,
                Width = 140,
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = UnpaidOrange,
                TabStop = false,
                UseVisualStyleBackColor = false,
            };
            customerPayButton.FlatAppearance.BorderSize = 0;
            customerPayButton.Click += (_, _) => ReceiveCustomerPayment();
            topBar.Controls.Add(customerPayButton);

            // Reprint (top bar, Ctrl+P): the receipt of the last sale or return again
            var reprintButton = new Button
            {
                Text = "Reprint",
                Dock = DockStyle.Right,
                Width = 100,
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Dark,
                TabStop = false,
                UseVisualStyleBackColor = false,
            };
            reprintButton.FlatAppearance.BorderColor = Color.Gray;
            reprintButton.Click += (_, _) => ReprintLast();
            topBar.Controls.Add(reprintButton);

            // Log out (top bar, right): back to the login screen, after the open-sale check of FormClosing
            var logOutButton = new Button
            {
                Text = "Log out",
                Dock = DockStyle.Right,
                Width = 110,
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Dark,
                TabStop = false,
                UseVisualStyleBackColor = false,
            };
            logOutButton.FlatAppearance.BorderColor = Color.Gray;
            logOutButton.Click += (_, _) => { if (!AppSession.LogOut()) FocusScan(); };
            topBar.Controls.Add(logOutButton);

            // Quick cash (F11): the exact total paid in cash (primary currency), no payment window
            _quickCashButton = MakeButton("CASH\n(F11)", 15F, async (_, _) => await QuickCashAsync());
            _quickCashButton.BackColor = Color.FromArgb(46, 125, 50);
            _quickCashButton.ForeColor = Color.White;
            _quickCashButton.FlatAppearance.BorderSize = 0;
            actionsTable.Controls.Add(_quickCashButton, 0, 1);

            // Unpaid (F3): the whole sale on a customer's account, with a manager's approval
            _unpaidButton = MakeButton("UNPAID\n(F3)", 15F, async (_, _) => await UnpaidAsync());
            _unpaidButton.BackColor = UnpaidOrange;
            _unpaidButton.ForeColor = Color.White;
            _unpaidButton.FlatAppearance.BorderSize = 0;
            actionsTable.Controls.Add(_unpaidButton, 1, 1);

            _payButton = MakeButton("PAY\n(F12)", 20F, async (_, _) => await PayOrRefundAsync());
            _payButton.BackColor = Accent;
            _payButton.ForeColor = Color.White;
            _payButton.FlatAppearance.BorderSize = 0;
            actionsTable.Controls.Add(_payButton, 2, 1);
        }

        private static Button MakeButton(string text, float fontSize, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                Margin = new Padding(3),
                Font = new Font("Segoe UI Semibold", fontSize, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(244, 246, 248),
                TabStop = false,
                UseVisualStyleBackColor = false,
            };
            button.FlatAppearance.BorderColor = Color.Silver;
            button.Click += onClick;
            return button;
        }

        #endregion

        #region Quick buttons

        /// <summary>(Re)loads the groups and quick buttons on the right. Also called when they are changed in the back office.</summary>
        public async Task LoadQuickButtonsAsync()
        {
            List<QuickGroupModel> groups;
            List<QuickButtonModel> buttons;
            try
            {
                groups = (await _quickButtonRepository.GetGroupsAsync(forCashier: true)).ToList();
                buttons = (await _quickButtonRepository.GetAllAsync(forCashier: true)).ToList();
                var columns = await _saleRepository.GetSettingAsync(QuickButtonStyle.ColumnsSetting);
                _quickColumns = int.TryParse(columns, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c)
                    ? Math.Clamp(c, QuickButtonStyle.MinColumns, QuickButtonStyle.MaxColumns)
                    : QuickButtonStyle.DefaultColumns;
            }
            catch (Exception ex)
            {
                quickHint.Text = "Could not load the quick buttons: " + ex.Message;
                return;
            }

            // Buttons of inactive or hidden groups do not show; buttons without a group go under "Other"
            var shownGroupIds = groups.Select(g => g.GroupId).ToHashSet();
            _quickButtons = buttons.Where(b => b.GroupId == null || shownGroupIds.Contains(b.GroupId.Value)).ToList();
            if (groups.Count > 0 && _quickButtons.Any(b => b.GroupId == null))
                groups.Add(new QuickGroupModel { GroupId = QuickGroupModel.NoGroupId, Name = "Other" });
            _quickGroups = groups;

            BuildGroupTabs();
            ShowQuickGroup(_quickGroups.Any(g => g.GroupId == _quickGroupId) ? _quickGroupId : _quickGroups.FirstOrDefault()?.GroupId ?? 0);
        }

        // The row of group tabs above the item buttons (hidden when there are no groups)
        private void BuildGroupTabs()
        {
            groupPanel.SuspendLayout();
            ClearButtons(groupPanel);
            foreach (var group in _quickGroups)
            {
                var button = new Button { Margin = new Padding(3), Tag = group };
                button.Click += (_, _) => { ShowQuickGroup(group.GroupId); FocusScan(); };
                groupPanel.Controls.Add(button);
            }
            groupPanel.Visible = _quickGroups.Count > 0;
            groupPanel.ResumeLayout();
        }

        // The item buttons of one group (all of them when there are no groups)
        private void ShowQuickGroup(int groupId)
        {
            _quickGroupId = groupId;
            foreach (var tab in groupPanel.Controls.OfType<Button>())
            {
                var group = (QuickGroupModel)tab.Tag!;
                QuickButtonStyle.ApplyGroup(tab, group.Name, group.Color, group.GroupId == groupId);
            }

            var items = _quickGroups.Count == 0
                ? _quickButtons
                : _quickButtons.Where(b => (b.GroupId ?? QuickGroupModel.NoGroupId) == groupId).ToList();

            quickPanel.SuspendLayout();
            ClearButtons(quickPanel);
            foreach (var item in items)
            {
                var button = new Button { Margin = new Padding(3) };
                var tabColor = _quickGroups.FirstOrDefault(g => g.GroupId == (item.GroupId ?? QuickGroupModel.NoGroupId))?.Color;
                QuickButtonStyle.Apply(button, item, tabColor);
                button.Click += (_, _) => QuickButtonPressed(item);
                quickPanel.Controls.Add(button);
            }
            quickHint.Visible = items.Count == 0;
            quickHint.Text = "No quick buttons yet. Add items without a barcode (bread, vegetables, dishes...) " +
                             "in the back office: Item > POS buttons.";
            quickPanel.ResumeLayout();
            SizeQuickButtons();
            quickPanel.AutoScrollPosition = Point.Empty;
        }

        private static void ClearButtons(Control panel)
        {
            foreach (var old in panel.Controls.OfType<Button>().ToList())
            {
                panel.Controls.Remove(old);
                old.Dispose();
            }
        }

        // _quickColumns item buttons and GroupColumns group tabs per row, filling the panel width
        private void SizeQuickButtons()
        {
            var width = quickPanel.ClientSize.Width - quickPanel.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;
            var buttonWidth = Math.Max(60, width / _quickColumns - 6);
            var buttonHeight = Math.Clamp(buttonWidth * 7 / 10, 56, 100);
            foreach (var button in quickPanel.Controls.OfType<Button>())
                button.Size = new Size(buttonWidth, buttonHeight);

            var groupWidth = Math.Max(80, (groupPanel.ClientSize.Width - groupPanel.Padding.Horizontal) / GroupColumns - 6);
            foreach (var tab in groupPanel.Controls.OfType<Button>())
                tab.Size = new Size(groupWidth, GroupButtonHeight);
        }

        private void quickPanel_Resize(object? sender, EventArgs e) => SizeQuickButtons();

        private async void reloadQuickMenuItem_Click(object? sender, EventArgs e)
        {
            await LoadQuickButtonsAsync();
            FocusScan();
        }

        // The number in the barcode box (from the keypad) is the quantity, or the weight for a weighted item.
        // Ask-price buttons: the number is the price ("2*15000" = 2 at 15,000).
        private void QuickButtonPressed(QuickButtonModel item)
        {
            if (item.AskPrice)
            {
                SellAtTypedPrice(item);
                return;
            }

            var text = scanBox.Text.Trim().TrimEnd('*').Trim();
            var quantity = 1m;
            if (text.Length > 0 && (!TryParseNumber(text, out quantity) || quantity <= 0))
            {
                ShowStatus("Type a quantity (or weight) with the keypad, then tap the item.", Color.Khaki);
                FocusScan();
                return;
            }
            if (text.Length == 0 && item.IsWeighted)
            {
                System.Media.SystemSounds.Hand.Play();
                ShowStatus($"Type the weight ({item.BaseUnit}) with the keypad, then tap {item.DisplayText}.", Color.Khaki);
                FocusScan();
                return;
            }

            if (AddItem(item, quantity)) scanBox.Clear();
            FocusScan();
        }

        private void SellAtTypedPrice(QuickButtonModel item)
        {
            var text = scanBox.Text.Trim();
            var quantity = 1m;
            var star = text.IndexOf('*');
            if (star > 0 && TryParseNumber(text[..star], out var q) && q > 0)
            {
                quantity = q;
                text = text[(star + 1)..].Trim();
            }
            if (!TryParseNumber(text, out var price) || price <= 0)
            {
                System.Media.SystemSounds.Hand.Play();
                ShowStatus($"Type the price of {item.DisplayText} with the keypad, then tap it.", Color.Khaki);
                FocusScan();
                return;
            }

            if (AddItem(item.WithPrice(Math.Round(price, 2)), quantity)) scanBox.Clear();
            FocusScan();
        }

        #endregion

        #region Keyboard and keypad

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            var scanEmpty = scanBox.Text.Length == 0;
            switch (keyData)
            {
                case Keys.Control | Keys.P: ReprintLast(); return true;
                case Keys.Control | Keys.M: if (_voiceButton.Visible) _ = VoiceAsync(); return true;
                case Keys.F1: FocusScan(); return true;
                case Keys.F2: SetQuantity(); return true;
                case Keys.F3: _ = UnpaidAsync(); return true;
                case Keys.F4: ToggleReturnMode(); return true;
                case Keys.F5: SetLineDiscount(); return true;
                case Keys.F6: if (!_returnMode) { discountBox.Focus(); discountBox.SelectAll(); } return true;
                case Keys.F7: ShowSales(); return true;
                case Keys.F8: _ = HoldAsync(); return true;
                case Keys.F9: _ = RecallAsync(); return true;
                case Keys.F10: VoidSale(); return true;
                case Keys.F11: _ = QuickCashAsync(); return true;
                case Keys.F12: _ = PayOrRefundAsync(); return true;
                case Keys.Escape:
                    if (_entry.Text.Length > 0) _entry.Clear(); else FocusScan();
                    return true;
                case Keys.Add when scanEmpty && ActiveControl == scanBox:
                    ChangeQuantity(+1); return true;
                case Keys.Subtract when scanEmpty && ActiveControl == scanBox:
                    ChangeQuantity(-1); return true;
                case Keys.Delete when scanEmpty && ActiveControl == scanBox:
                    DeleteSelectedLine(); return true;
                case Keys.Up when ActiveControl == scanBox:
                    MoveSelection(-1); return true;
                case Keys.Down when ActiveControl == scanBox:
                    MoveSelection(+1); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void entry_Enter(object? sender, EventArgs e)
        {
            if (sender is TextBox box) _entry = box;
        }

        private void KeypadPressed(string key)
        {
            var box = _entry;
            switch (key)
            {
                case "⌫":
                    if (box.SelectionLength > 0) box.SelectedText = string.Empty;
                    else if (box.SelectionStart > 0)
                    {
                        var at = box.SelectionStart;
                        box.Text = box.Text.Remove(at - 1, 1);
                        box.SelectionStart = at - 1;
                    }
                    break;
                case "C":
                    box.Clear();
                    break;
                case "Enter":
                    if (box == scanBox) _ = ScanAsync();
                    else FocusScan();
                    return;
                default:
                    box.SelectedText = key;   // types at the caret (replaces a selection)
                    break;
            }
            box.Focus();
        }

        private async void scanBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await ScanAsync();
        }

        private void discountBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            FocusScan();
        }

        private void FocusScan()
        {
            scanBox.Focus();
            scanBox.SelectAll();
            _entry = scanBox;
        }

        #endregion

        #region Scanning and lines

        private async Task ScanAsync()
        {
            var text = scanBox.Text.Trim();
            if (text.Length == 0) return;

            // A scale label: the item and its weight or price are in the barcode (appsettings.json "ScaleBarcode")
            if (ScaleBarcode.TryParse(text, out var label))
            {
                await AddScaleLabelAsync(label);
                return;
            }

            // "3*barcode" or "3*" + name: add 3 pieces
            var quantity = 1m;
            var star = text.IndexOf('*');
            if (star > 0 && TryParseNumber(text[..star], out var q) && q > 0)
            {
                quantity = q;
                text = text[(star + 1)..].Trim();
                if (text.Length == 0) { ShowStatus("Type or scan the item after the *.", Color.Khaki); return; }
            }

            try
            {
                // In memory first; not there (a new item, or the list is still loading): the database
                var matches = _items.Find(text);
                if (matches.Count == 0)
                {
                    matches = (await _saleRepository.FindItemAsync(text)).ToList();
                    _items.Remember(matches);
                }
                PosItemModel? item;
                if (matches.Count == 0)
                {
                    System.Media.SystemSounds.Hand.Play();
                    ShowStatus(ScaleBarcode.IsBadScaleLabel(text)
                        ? $"\"{text}\" looks like a scale label, but its last digit (check digit) is wrong. Scan the label again."
                        : $"Not found: \"{text}\"", Color.Salmon);
                    scanBox.SelectAll();
                    return;
                }
                if (matches.Count == 1)
                {
                    item = matches[0];
                }
                else
                {
                    using var picker = new PackagingPickerForm(matches, text);
                    if (picker.ShowDialog(this) != DialogResult.OK) { FocusScan(); return; }
                    item = picker.SelectedItem as PosItemModel;
                }

                if (item != null) AddItem(item, quantity);
                scanBox.Clear();
                FocusScan();
            }
            catch (Exception ex)
            {
                ShowStatus("Search failed: " + ex.Message, Color.Salmon);
            }
        }


        // Weight label: the weight is the quantity at the item's price.
        // Price label: a weighed item gets the weight that this price buys (price / price per kg);
        //              an item sold by piece is added once at the price on the label.
        private async Task AddScaleLabelAsync(ScaleLabel label)
        {
            try
            {
                var item = _items.FindScaleItem(label.ItemCode) ?? await _saleRepository.FindScaleItemAsync(label.ItemCode);
                if (item == null)
                {
                    System.Media.SystemSounds.Hand.Play();
                    ShowStatus($"Scale label: no scale product has code {label.ItemCode}. Set it on the item (Scale product).", Color.Salmon);
                    scanBox.SelectAll();
                    return;
                }

                bool added;
                if (label.Kind == ScaleValueKind.Weight)
                {
                    if (label.Value <= 0) { ShowStatus("The weight on the label is 0.", Color.Khaki); scanBox.SelectAll(); return; }
                    if (!item.IsWeighted)
                    {
                        ShowStatus($"{item.ItemName} is not sold by weight: tick \"Sold by weight\" on the item.", Color.Khaki);
                        scanBox.SelectAll();
                        return;
                    }
                    added = AddItem(item, label.Value);
                }
                else if (item.IsWeighted && item.SalePrice > 0)
                {
                    var weight = Math.Round(label.Value / item.SalePrice, 3);
                    if (weight <= 0) { ShowStatus("The price on the label is too small.", Color.Khaki); scanBox.SelectAll(); return; }
                    added = AddItem(item, weight);
                }
                else
                {
                    if (label.Value <= 0) { ShowStatus("The price on the label is 0.", Color.Khaki); scanBox.SelectAll(); return; }
                    added = AddItem(item.WithPrice(Math.Round(label.Value, 2)), 1);
                }

                if (added) scanBox.Clear();   // the big panel shows "weight x price = total"; stock warnings stay
                FocusScan();
            }
            catch (Exception ex)
            {
                ShowStatus("Search failed: " + ex.Message, Color.Salmon);
            }
        }

        #region Voice order

        // Voice order (back office: Item > POS buttons, "Voice order on the cashier"): the cashier presses Voice (Ctrl+M),
        // says the items - "1 pepsi can, 3 bread", English or Arabic - and presses Stop. OpenAI writes it out
        // (InvoiceReader.TranscribeAsync) and reads it into quantity + item (ReadSpokenSaleAsync); each item is then
        // found like a typed name and added. Several matches: the picker; not found: listed in the status line.
        public const string VoiceSetting = "pos_voice_order";   // "1" = shown (fn_setting)
        private const string VoicePrompt = "A cashier says what a customer buys: quantities and products, sometimes the packaging " +
                                           "(can, bottle, box, pack, kg). English or Arabic (Lebanese), often mixed.";
        private static readonly Color VoiceBlue = Color.FromArgb(29, 78, 160);
        private readonly Ai.VoiceRecorder _recorder = new();
        private readonly System.Windows.Forms.Timer _voiceLimit = new() { Interval = 30_000 };   // a recording stops after 30 s
        private Button _voiceButton = null!;
        private bool _voiceBusy;

        /// <summary>Shows or hides the Voice button as set in the back office (also called when that setting changes).</summary>
        public async Task LoadVoiceSettingAsync()
        {
            try { _voiceButton.Visible = await _saleRepository.GetSettingAsync(VoiceSetting, "0") == "1"; }
            catch { _voiceButton.Visible = false; }
            if (!_voiceButton.Visible && _recorder.IsRecording)
            {
                _recorder.Cancel();
                _voiceLimit.Stop();
                ShowVoiceButton(recording: false);
            }
        }

        private void ShowVoiceButton(bool recording)
        {
            _voiceButton.Text = recording ? "■ Stop" : "🎤 Voice";
            _voiceButton.BackColor = recording ? ReturnRed : VoiceBlue;
        }

        // First press: record. Second press (or 30 s): stop, read it and add the items.
        private async Task VoiceAsync()
        {
            if (_voiceBusy || _saving) return;
            if (!_recorder.IsRecording)
            {
                try { _recorder.Start(); }
                catch (Exception ex) { ShowStatus(ex.Message, Color.Salmon); return; }
                ShowVoiceButton(recording: true);
                _voiceLimit.Start();
                ShowStatus("Listening... say the items (\"1 pepsi can, 3 bread\"), then press Stop.", Color.FromArgb(120, 220, 190));
                return;
            }

            _voiceLimit.Stop();
            ShowVoiceButton(recording: false);
            string path;
            try { path = _recorder.Stop(); }
            catch (Exception ex) { ShowStatus(ex.Message, Color.Salmon); return; }

            _voiceBusy = true;
            _voiceButton.Enabled = false;
            _voiceButton.Text = "Reading...";
            try
            {
                ShowStatus("Reading the voice note...", Color.Gainsboro);
                var text = await Ai.InvoiceReader.TranscribeAsync(path, prompt: VoicePrompt);
                var order = await Ai.InvoiceReader.ReadSpokenSaleAsync(text);
                if (order.Lines.Count == 0)
                {
                    ShowStatus($"No item understood in: \"{text}\"", Color.Khaki);
                    return;
                }

                var missed = new List<string>();
                var added = 0;
                foreach (var line in order.Lines)
                {
                    var item = await FindSpokenItemAsync(line);
                    if (item != null && AddItem(item, line.Quantity > 0 ? line.Quantity : 1)) added++;
                    else missed.Add(line.Text.Length > 0 ? line.Text : line.ItemName);
                }
                if (missed.Count == 0) ShowStatus($"Added {added} item(s)  ·  heard: \"{text}\"", Color.FromArgb(120, 220, 190));
                else
                {
                    System.Media.SystemSounds.Hand.Play();
                    ShowStatus($"Not added: {string.Join(", ", missed)}  ·  heard: \"{text}\"", Color.Khaki);
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Voice: " + ex.Message, Color.Salmon);
            }
            finally
            {
                try { File.Delete(path); } catch { /* a temp file */ }
                _voiceBusy = false;
                _voiceButton.Enabled = true;
                ShowVoiceButton(recording: false);
                FocusScan();
            }
        }

        // The name with its packaging first ("pepsi can"), then the name alone; as said, then in the other language.
        // Several matches: the one with the packaging said, else the cashier picks. null = not found or not picked.
        private async Task<PosItemModel?> FindSpokenItemAsync(Ai.AiInvoiceLine line)
        {
            var names = new[] { line.ItemName, line.ItemNameAlt }
                .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).Distinct().ToList();
            var searches = names.Select(n => string.IsNullOrWhiteSpace(line.Packaging) ? null : $"{n} {line.Packaging.Trim()}")
                .Concat(names).OfType<string>().ToList();

            var matches = new List<PosItemModel>();
            foreach (var search in searches)
            {
                matches = _items.Find(search);
                if (matches.Count == 0)
                {
                    matches = (await _saleRepository.FindItemAsync(search)).ToList();
                    _items.Remember(matches);
                }
                if (matches.Count > 0) break;
            }
            if (matches.Count <= 1) return matches.FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(line.Packaging))
            {
                var withPackaging = matches.Where(m => m.PackagingName.Contains(line.Packaging.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (withPackaging.Count == 1) return withPackaging[0];
            }
            using var picker = new PackagingPickerForm(matches, line.Text.Length > 0 ? line.Text : line.ItemName);
            return picker.ShowDialog(this) == DialogResult.OK ? picker.SelectedItem as PosItemModel : null;
        }

        #endregion

        // The same packaging at the same price adds to its line; otherwise a new line. False when not added.
        private bool AddItem(PosItemModel item, decimal quantity)
        {
            if (!item.IsWeighted && quantity % 1 != 0)
            {
                ShowStatus($"{item.ItemName} is sold in whole units only.", Color.Khaki);
                return false;
            }

            var line = _lines.FirstOrDefault(l => l.PackagingId == item.PackagingId && l.UnitPrice == item.SalePrice && l.Discount == 0);
            if (line != null)
            {
                line.Quantity += quantity;
            }
            else
            {
                line = new PosLine
                {
                    PackagingId = item.PackagingId,
                    ProductId = item.ProductId,
                    ItemName = item.ItemName,
                    Barcode = item.Barcode,
                    Factor = item.Factor,
                    IsWeighted = item.IsWeighted,
                    BaseUnit = item.BaseUnit,
                    StockQty = item.StockQty,
                    VatRate = item.VatRate,
                    Quantity = quantity,
                    UnitPrice = item.SalePrice,
                };
                _lines.Add(line);
            }

            SelectLine(line);
            ShowLastItem(line);

            var needed = _lines.Where(l => l.ProductId == line.ProductId).Sum(l => l.Quantity * l.Factor);
            if (_returnMode)
                ShowStatus("Coming back. Scan the next item, or REFUND (F12).", Color.White);
            else if (needed > item.StockQty)
                ShowStatus($"Stock check: only {item.StockQty:#,0.###} {item.BaseUnit} in stock.", Color.Khaki);
            else if (item.SalePrice == 0)
                ShowStatus("This item has no price. A manager must set it in the item list.", Color.Khaki);
            else if (line.PromoDiscount > 0)
                ShowStatus($"Promotion: {line.PromoName}", Color.FromArgb(120, 220, 190));
            else
                ShowStatus("Ready", Color.Gainsboro);
            return true;
        }

        private PosLine? SelectedLine => linesGrid.CurrentRow?.DataBoundItem as PosLine;

        private void SelectLine(PosLine line)
        {
            var index = _lines.IndexOf(line);
            if (index < 0 || index >= linesGrid.Rows.Count) return;
            linesGrid.CurrentCell = linesGrid.Rows[index].Cells.Cast<DataGridViewCell>().First(c => c.Visible);
            linesGrid.FirstDisplayedScrollingRowIndex = Math.Max(0, index - 3);
        }

        private void MoveSelection(int step)
        {
            if (_lines.Count == 0) return;
            var index = SelectedLine == null ? _lines.Count - 1 : _lines.IndexOf(SelectedLine) + step;
            SelectLine(_lines[Math.Clamp(index, 0, _lines.Count - 1)]);
        }

        // Qty / Line disc. use the number typed in the barcode box for the selected line (the cashier cannot change prices)
        private bool TryTakeNumber(string what, out decimal value, out bool percent)
        {
            value = 0;
            percent = false;
            if (SelectedLine == null)
            {
                ShowStatus("Select a line first.", Color.Khaki);
                return false;
            }
            var text = scanBox.Text.Trim();
            if (text.EndsWith('%')) { percent = true; text = text[..^1]; }
            if (!TryParseNumber(text, out value))
            {
                ShowStatus($"Type the {what} with the keypad, then press the button.", Color.Khaki);
                FocusScan();
                return false;
            }
            return true;
        }

        private void SetQuantity()
        {
            if (!TryTakeNumber("quantity", out var qty, out _)) return;
            var line = SelectedLine!;
            var check = SaleValidator.ValidateLine(new PosLine { ItemName = line.ItemName, IsWeighted = line.IsWeighted, Quantity = qty, UnitPrice = line.UnitPrice }, _lines.IndexOf(line));
            if (!check.IsValid) { ShowStatus(check.Errors[0].Message, Color.Khaki); return; }

            line.Quantity = qty;
            if (line.Discount > line.Quantity * line.UnitPrice) line.Discount = 0;
            DoneWithNumber(line);
        }

        private void SetLineDiscount()
        {
            if (!TryTakeNumber("discount (amount or 10%)", out var value, out var percent)) return;
            var line = SelectedLine!;
            var gross = line.Quantity * line.UnitPrice;
            var discount = Math.Round(percent ? gross * value / 100 : value, 2);
            if (discount < 0 || discount > gross)
            {
                ShowStatus("The discount must be between 0 and the line amount.", Color.Khaki);
                return;
            }
            line.Discount = discount;
            DoneWithNumber(line);
        }

        private void DoneWithNumber(PosLine line)
        {
            scanBox.Clear();
            ShowLastItem(line);
            ShowStatus("Ready", Color.Gainsboro);
            FocusScan();
        }

        private void ChangeQuantity(int step)
        {
            var line = SelectedLine;
            if (line == null) return;
            if (line.Quantity + step <= 0)
            {
                DeleteSelectedLine();
                return;
            }
            line.Quantity += step;
            if (line.Discount > line.Quantity * line.UnitPrice) line.Discount = 0;
            ShowLastItem(line);
            FocusScan();
        }

        private void DeleteSelectedLine()
        {
            var line = SelectedLine;
            if (line == null) return;
            var index = _lines.IndexOf(line);
            _lines.Remove(line);
            ShowStatus($"Removed: {line.ItemName}", Color.Gainsboro);
            if (_lines.Count > 0) SelectLine(_lines[Math.Min(index, _lines.Count - 1)]);
            FocusScan();
        }

        #endregion

        #region Totals

        private decimal SubTotal => _lines.Sum(l => l.LineTotal);

        // The TVA of the sale on the screen, as fn_save_sale works it out (Vat.cs). discount = the whole invoice discount.
        private decimal SaleVat(decimal discount) =>
            Vat.OfSale(_lines.Select(l => (Math.Round(l.Quantity * l.UnitPrice - l.TotalDiscount, 2, MidpointRounding.AwayFromZero), l.VatRate)).ToList(),
                discount, _vat);

        // What the customer pays: the sub total less the invoice discount, plus the TVA when the prices are without it
        private decimal SaleTotal(decimal discount) => SubTotal - discount + (_vat.AddsToTotal ? SaleVat(discount) : 0);

        // Invoice discount from the box: an amount, or a percent of the sub total when % is pressed.
        // An invoice promotion (_promoDiscount) comes on top of it.
        private bool TryGetInvoiceDiscount(out decimal discount)
        {
            discount = 0;
            var text = discountBox.Text.Trim();
            if (text.Length == 0) return true;
            if (!TryParseNumber(text, out var value) || value < 0) return false;
            discount = Math.Round(percentCheck.Checked ? SubTotal * value / 100 : value, 2);
            return true;
        }

        private void discountBox_TextChanged(object? sender, EventArgs e) => UpdateTotals();

        private void UpdateTotals()
        {
            var sub = SubTotal;
            var validDiscount = TryGetInvoiceDiscount(out var discount);
            discountBox.BackColor = validDiscount && discount + _promoDiscount <= sub ? SystemColors.Window : Color.MistyRose;
            var invoiceDiscount = (validDiscount ? discount : 0) + _promoDiscount;
            var vat = SaleVat(invoiceDiscount);
            var total = sub - invoiceDiscount + (_vat.AddsToTotal ? vat : 0);

            // Under the captions: the invoice promotion and the TVA (in the total, or added to it)
            var notes = new List<string>();
            if (_promoDiscount > 0) notes.Add($"Promo −{_promoDiscount:#,0}");
            if (vat != 0) notes.Add(_vat.PricesInclude ? $"TVA incl. {vat:#,0}" : $"TVA +{vat:#,0}");
            _promoLabel.Text = string.Join("  ·  ", notes);
            _promoTip.SetToolTip(_promoLabel, _promoDiscount > 0 ? _promoName : null);
            subTotalCaption.Text = $"Sub total ({_lines.Count})";
            subTotalValue.Text = sub.ToString("#,0");
            totalValue.Text = total.ToString("#,0");
            totalUsdValue.Text = _currencies.FormatSecond(total);
            FitLeftSide();

            // The customer sees the same total, and what the discounts and promotions take off
            var saved = _lines.Sum(l => l.TotalDiscount) + (validDiscount ? discount : 0) + _promoDiscount;
            _display?.ShowTotals(_lines.Count, saved, total, _currencies, _returnMode);
        }

        // The left side is the narrow one (the quick buttons have the room): the captions column of the totals takes a
        // share of the width, and the amounts and the keypad / action buttons shrink their font when their text would
        // not show whole, back to their own size when there is room again. Called on resize and when the totals change.
        private readonly Dictionary<Control, float> _designFontSize = new();

        private void FitLeftSide()
        {
            if (bottomTable.Width <= 0) return;
            totalsTable.ColumnStyles[0].Width = Math.Clamp(totalsTable.Width * 0.34F, 95F, 150F);

            foreach (var label in new[] { totalValue, subTotalValue, totalUsdValue })
                FitFont(label, label.Text, label.ClientSize.Width - 4, label.ClientSize.Height);
            foreach (var button in Descendants(bottomTable).OfType<Button>())
                FitFont(button, button.Text, button.ClientSize.Width - 10, button.ClientSize.Height - 6);
        }

        private void FitFont(Control control, string text, int width, int height)
        {
            if (width <= 0 || height <= 0 || string.IsNullOrEmpty(text)) return;
            if (!_designFontSize.TryGetValue(control, out var max)) _designFontSize[control] = max = control.Font.Size;

            var size = max;
            for (; size > 8F; size -= 0.5F)
            {
                using var font = new Font(control.Font.FontFamily, size, control.Font.Style);
                var needed = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.NoPrefix);
                if (needed.Width <= width && needed.Height <= height) break;
            }
            if (Math.Abs(control.Font.Size - size) < 0.01F) return;
            control.Font = new Font(control.Font.FontFamily, size, control.Font.Style);
        }

        private static IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                yield return child;
                foreach (var inner in Descendants(child)) yield return inner;
            }
        }

        private void linesGrid_DataBindingComplete(object? sender, DataGridViewBindingCompleteEventArgs e)
        {
            foreach (DataGridViewColumn column in linesGrid.Columns)
            {
                if (column.ValueType == typeof(decimal))
                {
                    column.DefaultCellStyle.Format = column.DataPropertyName == nameof(PosLine.Quantity) ? "#,0.###" : "#,0";
                    column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                    column.FillWeight = 22;
                }
            }
            if (linesGrid.Columns[nameof(PosLine.ItemName)] is { } name) name.FillWeight = 60;
            if (linesGrid.Columns[nameof(PosLine.LineTotal)] is { } total)
                total.DefaultCellStyle.Font = new Font(linesGrid.Font, FontStyle.Bold);
            FitGridColumns();
        }

        // Each number column gets the width of its widest text (header or amount); the item name keeps at least a
        // third of the grid. If the grid is too narrow even so, the numbers win: the name is the one cut with "...".
        private void FitGridColumns()
        {
            if (linesGrid.Columns.Count == 0 || linesGrid.ClientSize.Width <= 0) return;
            const int padding = 16;
            var numbersWidth = 0;
            foreach (DataGridViewColumn column in linesGrid.Columns)
            {
                if (!column.Visible || column.ValueType != typeof(decimal)) continue;
                var font = column.DefaultCellStyle.Font ?? linesGrid.Font;
                var widest = TextRenderer.MeasureText(column.HeaderText, linesGrid.ColumnHeadersDefaultCellStyle.Font ?? linesGrid.Font).Width;
                foreach (DataGridViewRow row in linesGrid.Rows)
                {
                    var text = row.Cells[column.Index].FormattedValue?.ToString();
                    if (!string.IsNullOrEmpty(text))
                        widest = Math.Max(widest, TextRenderer.MeasureText(text, font).Width);
                }
                var width = widest + padding;
                column.MinimumWidth = Math.Max(2, width);
                column.FillWeight = width;   // no more than it needs: the rest goes to the name
                numbersWidth += width;
            }
            if (linesGrid.Columns[nameof(PosLine.ItemName)] is { } name)
            {
                var available = linesGrid.ClientSize.Width - numbersWidth - (linesGrid.RowHeadersVisible ? linesGrid.RowHeadersWidth : 0) - 4;
                name.MinimumWidth = 2;
                name.FillWeight = Math.Max(1, available);
            }
        }

        #endregion

        #region Pay, hold, recall, void

        private async Task PayAsync()
        {
            if (!ValidateSale(out var discount)) return;
            var total = SaleTotal(discount);

            using var payment = new PaymentForm(total, _currencies);
            if (payment.ShowDialog(this) != DialogResult.OK) { FocusScan(); return; }

            await SaveSaleAsync(payment.Payments, discount);
        }

        // Quick cash (F11): the customer pays the exact total in cash, in the primary currency. No payment window, no change.
        private async Task QuickCashAsync()
        {
            if (_returnMode) { ShowStatus("Quick cash is for sales. Use REFUND (F12) for a return.", Color.Khaki); return; }
            if (_saving) return;
            if (!ValidateSale(out var discount)) return;
            var total = SaleTotal(discount);

            var cash = new SalePaymentModel { Method = PaymentMethod.Cash, Currency = _currencies.Primary.Code, Amount = total };
            await SaveSaleAsync(new[] { cash }, discount);
        }

        // Unpaid (F3): nothing is paid now, the whole total goes on a customer's account (what they owe us).
        // Needs the customer (an existing one, or a new one with name and phone) and a Manager's password
        // (a logged-in Manager goes straight on).
        private async Task UnpaidAsync()
        {
            if (_returnMode) { ShowStatus("Unpaid is for sales. Use REFUND (F12) for a return.", Color.Khaki); return; }
            if (_saving || _askingUnpaid) return;
            if (_lines.Count == 0) { ShowStatus("Scan the items first.", Color.Khaki); return; }
            if (!ValidateSale(out var discount)) return;
            var total = SaleTotal(discount);
            if (total <= 0) { ShowStatus("There is nothing to leave unpaid.", Color.Khaki); return; }

            try
            {
                _askingUnpaid = true;
                var customer = await CashierDialogs.ChooseCustomerAsync(this, total, _currencies);
                if (customer == null) { FocusScan(); return; }

                var approver = AppSession.IsManager
                    ? AppSession.CurrentUser
                    : await CashierDialogs.AskManagerApprovalAsync(this,
                        $"Unpaid sale of {_currencies.FormatPrimary(total)} for {customer.Name}. Only a manager can allow it.");
                if (approver == null)
                {
                    ShowStatus("Unpaid sale not allowed without a manager password.", Color.Salmon);
                    FocusScan();
                    return;
                }

                var onAccount = new SalePaymentModel { Method = PaymentMethod.OnAccount, Currency = _currencies.Primary.Code, Amount = total };
                await SaveSaleAsync(new[] { onAccount }, discount, customer, approver);
            }
            finally
            {
                _askingUnpaid = false;
            }
        }

        private bool _askingUnpaid;   // the customer / manager windows of Unpaid are open
        private bool _saving;   // stops a double press of F11 / F12 from saving the same sale twice

        // discount: the whole invoice discount (typed + invoice promotion), as ValidateSale gives it.
        // customer + approver: an unpaid sale (the payments are on account)
        private async Task SaveSaleAsync(IEnumerable<SalePaymentModel> payments, decimal discount,
            CustomerModel? customer = null, UserModel? approver = null)
        {
            if (_saving) return;
            try
            {
                _saving = true;
                UseWaitCursor = true;
                if (customer is { CustomerId: 0 })   // new: added only now, after the manager approved
                    customer.CustomerId = await new CustomerRepository().SaveAsync(customer);
                var result = await _saleRepository.SaveSaleAsync(_lines, payments, discount, _heldSaleId, AppConfig.CurrentUserId, customer?.CustomerId,
                    Math.Min(_promoDiscount, discount), _promoName);
                PrintReceipt(result.SaleId);
                if (customer != null && approver != null)
                {
                    try
                    {
                        await _saleRepository.AddAuditAsync("unpaid_sale_approved", "sales_invoices", result.SaleId,
                            new { ApprovedBy = approver.UserId, ApprovedByName = approver.FullName, result.InvoiceNo, result.TotalLbp,
                                  customer.CustomerId, CustomerName = customer.Name });
                    }
                    catch { /* the sale is saved; the approval note is extra */ }
                }
                ClearSale();
                _display?.ShowThanks(result.TotalLbp, customer != null ? null : result.ChangeLbp, _currencies);

                lastItemName.Text = $"Invoice {result.InvoiceNo}";
                if (customer != null)
                {
                    lastItemPrice.Text = $"Unpaid  {result.TotalLbp:#,0}";
                    ShowStatus($"{customer.Name} owes {_currencies.FormatPrimary(result.TotalLbp)} for this sale  ·  next customer", Color.FromArgb(120, 220, 190));
                    return;
                }
                lastItemPrice.Text = $"Change  {result.ChangeLbp:#,0}";
                var changeSecond = result.ChangeLbp > 0 ? _currencies.FormatSecond(result.ChangeLbp) : string.Empty;
                ShowStatus($"Total {_currencies.FormatPrimary(result.TotalLbp)}"
                           + (changeSecond.Length > 0 ? $"  ·  change {changeSecond}" : string.Empty) + "  ·  next customer",
                    Color.FromArgb(120, 220, 190));
            }
            catch (Exception ex)
            {
                // Nothing was saved (fn_save_sale is all or nothing); the sale stays on the screen
                MessageBox.Show(this, "The sale was not saved:\n" + (ex is Npgsql.PostgresException pg ? pg.MessageText : ex.Message),
                    customer != null ? "Unpaid sale" : "Pay", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _saving = false;
                UseWaitCursor = false;
                FocusScan();
            }
        }

        private async Task HoldAsync()
        {
            if (_returnMode) { ShowStatus("A return cannot be held: refund (F12) or cancel it (F10).", Color.Khaki); return; }
            if (_lines.Count == 0) { ShowStatus("Nothing to hold.", Color.Khaki); return; }
            if (!ValidateSale(out var discount)) return;
            // The promotions come back by themselves when the sale is recalled; a typed discount does not
            if (discount > _promoDiscount && MessageBox.Show(this, "The invoice discount is not kept on a held sale. Hold anyway?", "Hold",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            try
            {
                var id = await _saleRepository.HoldSaleAsync(_lines, _heldSaleId, AppConfig.CurrentUserId);
                ClearSale();
                lastItemName.Text = "Sale held";
                lastItemPrice.Text = $"#{id}";
                ShowStatus("Recall it with F9 to finish it.", Color.Gainsboro);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not hold the sale:\n" + ex.Message, "Hold", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                FocusScan();
            }
        }

        private async Task RecallAsync()
        {
            if (_returnMode) { ShowStatus("Go back to selling (F4) to recall a held sale.", Color.Khaki); return; }
            if (_lines.Count > 0)
            {
                ShowStatus("Finish, hold (F8) or void (F10) the current sale first.", Color.Khaki);
                return;
            }

            using var form = new HeldSalesForm();
            if (form.ShowDialog(this) != DialogResult.OK || form.Selected == null) { FocusScan(); return; }

            try
            {
                var lines = await _saleRepository.GetHeldLinesAsync(form.Selected.SaleId);
                ClearSale();
                foreach (var l in lines)
                {
                    _lines.Add(new PosLine
                    {
                        PackagingId = l.PackagingId,
                        ProductId = l.ProductId,
                        ItemName = l.ItemName,
                        Barcode = l.Barcode,
                        Factor = l.Factor,
                        IsWeighted = l.IsWeighted,
                        BaseUnit = l.BaseUnit,
                        StockQty = l.StockQty,
                        VatRate = l.VatRate,
                        Quantity = l.Quantity,
                        UnitPrice = l.UnitPrice,
                        Discount = l.Discount,
                    });
                }
                _heldSaleId = form.Selected.SaleId;
                UpdateInfo();
                lastItemName.Text = $"Recalled sale #{_heldSaleId}";
                lastItemPrice.Text = SubTotal.ToString("#,0");
                ShowStatus("Pay (F12) to finish it, or hold it again (F8).", Color.Gainsboro);
                if (_lines.Count > 0) SelectLine(_lines[^1]);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not recall the sale:\n" + ex.Message, "Recall", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                FocusScan();
            }
        }

        // Sales (F7): the invoices of this cashier (a Manager can see every cashier); the sale on the screen stays
        private void ShowSales()
        {
            using var form = new SalesHistoryForm();
            form.ShowDialog(this);
            FocusScan();
        }

        // Customer pays: money for earlier unpaid sales (Unpaid F3); the sale on the screen stays
        private void ReceiveCustomerPayment()
        {
            using var form = new CustomerPaymentForm(_currencies);
            form.ShowDialog(this);
            if (form.Received) ShowStatus("Customer payment received.", Color.FromArgb(120, 220, 190));
            FocusScan();
        }

        private Task PayOrRefundAsync() => _returnMode ? RefundAsync() : PayAsync();

        // Return (F4): only with a Manager's password (a logged-in Manager goes straight in).
        // The screen turns red; the items on it are the ones the customer brings back.
        // Items already scanned can be turned into a return (scan first, then Return), and back into a sale.
        // F4 again goes back to selling.
        private async void ToggleReturnMode()
        {
            if (_lines.Count > 0)
            {
                if (_heldSaleId.HasValue)
                {
                    MessageBox.Show(this, "This is a recalled held sale: it cannot become a return.\nPay it, hold it again or void it first.",
                        "Return", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    FocusScan();
                    return;
                }
                var question = _returnMode
                    ? $"Turn these {_lines.Count} line(s) back into a sale?"
                    : $"Turn these {_lines.Count} line(s) into a RETURN?\nThe customer brings them back and gets the money.";
                if (MessageBox.Show(this, question, "Return", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    FocusScan();
                    return;
                }
            }

            if (!_returnMode)
            {
                _returnApprover = AppSession.IsManager ? AppSession.CurrentUser : await CashierDialogs.AskManagerApprovalAsync(this, "Only a manager can open a return.");
                if (_returnApprover == null)
                {
                    ShowStatus("Return not allowed without a manager password.", Color.Salmon);
                    FocusScan();
                    return;
                }
            }
            SetReturnMode(!_returnMode);
            if (_lines.Count > 0 && SelectedLine is { } line) ShowLastItem(line);
        }

        private void SetReturnMode(bool on)
        {
            _returnMode = on;
            ApplyPromotions();   // a return has no promotions
            UpdateTotals();
            if (!on) _returnApprover = null;   // the next return needs a manager again
            var back = on ? ReturnRed : Dark;
            topBar.BackColor = back;
            lastItemPanel.BackColor = back;
            _payButton.Text = on ? "REFUND\n(F12)" : "PAY\n(F12)";
            _payButton.BackColor = on ? ReturnRed : Accent;
            _returnButton.Text = on ? "Sale  (F4)" : "Return  (F4)";
            _returnButton.BackColor = on ? Color.FromArgb(253, 226, 222) : Color.FromArgb(244, 246, 248);
            _holdButton.Enabled = _recallButton.Enabled = _quickCashButton.Enabled = _unpaidButton.Enabled = !on;
            _quickCashButton.BackColor = on ? Color.FromArgb(200, 205, 210) : Color.FromArgb(46, 125, 50);
            _unpaidButton.BackColor = on ? Color.FromArgb(200, 205, 210) : UnpaidOrange;
            discountBox.Clear();
            discountBox.Enabled = percentCheck.Enabled = !on;   // a return has no invoice discount
            totalCaption.Text = on ? "Refund" : "TOTAL";
            totalValue.ForeColor = on ? ReturnRed : Dark;
            lastItemName.Text = on ? "RETURN" : "Welcome";
            lastItemPrice.Text = on ? "Scan what comes back" : string.Empty;
            ShowStatus(on ? "Scan the items the customer brings back, then REFUND (F12). F4 = back to selling."
                          : "Ready", on ? Color.White : Color.Gainsboro);
            UpdateInfo();
            FocusScan();
        }

        // Saves the return invoice (the manager approved it when Return was pressed); asks how the money goes back
        private async Task RefundAsync()
        {
            if (_returnApprover is not { } approver) { SetReturnMode(false); return; }   // never without a manager
            if (_lines.Count == 0) { ShowStatus("Scan the items that come back first.", Color.Khaki); return; }
            if (!ValidateSale(out _)) return;
            var total = SaleTotal(0);   // a return has no invoice discount

            if (CashierDialogs.ChooseRefund(this, total, _currencies) is not { } how) { FocusScan(); return; }

            try
            {
                UseWaitCursor = true;
                var result = await _saleRepository.SaveReturnAsync(_lines, how.Method, how.Currency, AppConfig.CurrentUserId);
                PrintReceipt(result.ReturnId);
                try
                {
                    await _saleRepository.AddAuditAsync("refund_approved", "sales_invoices", result.ReturnId,
                        new { ApprovedBy = approver.UserId, ApprovedByName = approver.FullName, result.InvoiceNo, result.RefundLbp });
                }
                catch { /* the return is saved; the approval note is extra */ }

                ClearSale();
                SetReturnMode(false);
                var give = _currencies.Find(how.Currency) is { IsPrimary: false } paidIn
                    ? paidIn.Format(result.RefundAmount)
                    : _currencies.FormatPrimary(result.RefundLbp);
                lastItemName.Text = $"Return {result.InvoiceNo}";
                lastItemPrice.Text = $"Give back {give}";
                ShowStatus("Items are back in stock  ·  next customer", Color.FromArgb(120, 220, 190));
            }
            catch (Exception ex)
            {
                // Nothing was saved (fn_save_return is all or nothing); the return stays on the screen
                MessageBox.Show(this, "The return was not saved:\n" + (ex is Npgsql.PostgresException pg ? pg.MessageText : ex.Message),
                    "Refund", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UseWaitCursor = false;
                FocusScan();
            }
        }

        private void VoidSale()
        {
            if (_lines.Count == 0)
            {
                ClearSale();
                if (_returnMode) SetReturnMode(false);
                FocusScan();
                return;
            }
            var message = _returnMode ? "Cancel this return? All lines are removed."
                : _heldSaleId.HasValue
                    ? $"Clear this sale from the screen?\nHeld sale #{_heldSaleId} stays held (delete it from Recall if needed)."
                    : "Void this sale? All lines are removed.";
            if (MessageBox.Show(this, message, _returnMode ? "Cancel return" : "Void sale", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            var wasReturn = _returnMode;
            ClearSale();
            if (wasReturn) SetReturnMode(false);
            ShowStatus(wasReturn ? "Return cancelled." : "Sale voided.", Color.Gainsboro);
            FocusScan();
        }

        // Lines + invoice discount; marks the wrong lines in the grid.
        // discount: the whole invoice discount = the one typed + the invoice promotion.
        private bool ValidateSale(out decimal discount)
        {
            if (!TryGetInvoiceDiscount(out discount))
            {
                ShowStatus("The invoice discount is not a valid number.", Color.Khaki);
                discountBox.Focus();
                return false;
            }
            discount += _promoDiscount;

            var validation = SaleValidator.ValidateSale(_lines, discount);
            foreach (DataGridViewRow row in linesGrid.Rows) row.Cells.Cast<DataGridViewCell>().ToList().ForEach(c => c.ErrorText = string.Empty);
            foreach (var error in validation.Errors.Where(e => e.LineIndex is int i && i < linesGrid.Rows.Count))
            {
                var column = error.Field != null ? linesGrid.Columns[error.Field] : null;
                linesGrid[(column ?? linesGrid.Columns[nameof(PosLine.ItemName)]!).Index, error.LineIndex!.Value].ErrorText = error.Message;
            }
            if (validation.IsValid) return true;

            MessageBox.Show(this, validation.ToMessage(), "Check the sale", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private void ClearSale()
        {
            _lines.Clear();
            _heldSaleId = null;
            discountBox.Clear();
            percentCheck.Checked = false;
            scanBox.Clear();
            lastItemName.Text = "Welcome";
            lastItemPrice.Text = string.Empty;
            UpdateInfo();
            UpdateTotals();
            if (DateTime.Now - _promotionsLoadedAt > PromotionsAge) _ = LoadPromotionsAsync(betweenSales: true);
        }

        private void CashierForm_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (_lines.Count == 0) return;
            if (MessageBox.Show(this, "A sale is still open. Close the cashier anyway? (The open sale is lost - hold it first to keep it.)",
                    "Cashier", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                e.Cancel = true;
        }

        #endregion

        #region Helpers

        private void ShowLastItem(PosLine line)
        {
            _display?.ShowItem(line);
            lastItemName.Text = line.ItemName;
            lastItemPrice.Text = line.TotalDiscount > 0
                ? $"{line.Quantity:#,0.###} x {line.UnitPrice:#,0} - {line.TotalDiscount:#,0} = {line.LineTotal:#,0}"
                : $"{line.Quantity:#,0.###} x {line.UnitPrice:#,0} = {line.LineTotal:#,0}";
        }

        private void ShowStatus(string text, Color color)
        {
            statusLabel.Text = text;
            statusLabel.ForeColor = color;
        }

        private static bool TryParseNumber(string text, out decimal value) =>
            decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value)
            || decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out value);

        #endregion

        private void quickPanel_Paint(object sender, PaintEventArgs e)
        {

        }

        private void functionTable_Paint(object sender, PaintEventArgs e)
        {

        }

        private void actionsTable_Paint(object sender, PaintEventArgs e)
        {

        }
    }
}
