using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Inventory.Models
{
    // One editable line in the purchase add / edit grid. Qty, Unit cost, Discount and Line total can be edited:
    // type the unit cost and the line total follows it, or type the line total and the unit cost is worked out from it
    // (PropertyChanged keeps the grid and the totals up to date).
    public class PurchaseEditLine : INotifyPropertyChanged
    {
        private decimal _quantity;
        private decimal _unitCost;
        private decimal _discount;

        [Browsable(false)] public int PackagingId { get; init; }
        [Browsable(false)] public int ProductId { get; init; }
        [DisplayName("Item"), ReadOnly(true)] public string ItemName { get; init; } = string.Empty;
        [DisplayName("Packaging"), ReadOnly(true)] public string PackagingName { get; init; } = string.Empty;
        [DisplayName("Barcode"), ReadOnly(true)] public string? Barcode { get; init; }
        [Browsable(false)] public decimal Factor { get; init; } = 1;        // base units in one packaging
        [Browsable(false)] public string BaseUnit { get; init; } = string.Empty;
        [Browsable(false)] public bool IsWeighted { get; init; }           // false = whole base units only

        [DisplayName("Qty")]
        public decimal Quantity
        {
            get => _quantity;
            set { if (_quantity == value) return; _quantity = value; OnPropertyChanged(); KeepTypedTotal(); OnPropertyChanged(nameof(LineTotal)); }
        }

        [DisplayName("Unit cost")]
        public decimal UnitCost
        {
            get => _unitCost;
            set
            {
                if (_unitCost == value) return;
                _unitCost = value;
                _typedTotal = null;   // the unit cost typed: the line total follows it again
                OnPropertyChanged();
                OnPropertyChanged(nameof(LineTotal));
            }
        }

        /// <summary>Amount off the whole line, in the purchase currency (typed as an amount or "10%").</summary>
        [DisplayName("Discount")]
        public decimal Discount
        {
            get => _discount;
            set { if (_discount == value) return; _discount = value; OnPropertyChanged(); KeepTypedTotal(); OnPropertyChanged(nameof(LineTotal)); }
        }

        /// <summary>
        /// Qty x unit cost - discount. It can also be typed (the amount on the supplier's invoice): the unit cost is then
        /// worked out from it, (line total + discount) / qty, and stays worked out from it when the qty or the discount change,
        /// until a unit cost is typed again.
        /// </summary>
        [DisplayName("Line total")]
        public decimal LineTotal
        {
            get => Math.Round(Quantity * UnitCost - Discount, 2);
            set
            {
                _typedTotal = value;
                KeepTypedTotal();
                OnPropertyChanged(nameof(LineTotal));
            }
        }

        private decimal? _typedTotal;   // the line total typed, while the unit cost is worked out from it

        // Unit cost = (typed line total + discount) / qty, 4 decimals (as saved). Nothing to divide by while the qty is 0.
        private void KeepTypedTotal()
        {
            if (_typedTotal is not { } total || Quantity == 0) return;
            var cost = Math.Max(0, Math.Round((total + Discount) / Quantity, 4));
            if (_unitCost == cost) return;
            _unitCost = cost;
            OnPropertyChanged(nameof(UnitCost));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
