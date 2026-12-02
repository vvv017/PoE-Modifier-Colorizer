namespace GgpkColorizer;

internal sealed class AccessibleGrid : DataGridView
{
    public AccessibleGrid()
    {
        DoubleBuffered = true;
    }

    public UiText Language { get; set; } = UiText.For("zh-TW");

    protected override void OnColumnAdded(DataGridViewColumnEventArgs eventArgs)
    {
        if (eventArgs.Column is DataGridViewTextBoxColumn)
            eventArgs.Column.CellTemplate = new TextCell();
        else if (eventArgs.Column is DataGridViewLinkColumn)
            eventArgs.Column.CellTemplate = new LinkCell();
        base.OnColumnAdded(eventArgs);
    }

    private static string CellName(DataGridViewCell? cell)
    {
        if (cell?.DataGridView is not AccessibleGrid grid ||
            cell.OwningColumn is not DataGridViewColumn column ||
            cell.OwningRow is null)
        {
            return string.Empty;
        }

        // Filtering rebuilds visible rows, so RowIndex avoids WinForms' quadratic lookup.
        string name = string.Format(
            grid.Language["accessibility.cellName"],
            column.HeaderText,
            cell.RowIndex);
        if (column.SortMode == DataGridViewColumnSortMode.NotSortable)
            return name;

        string sortKey = grid.SortedColumn == column ? grid.SortOrder switch
        {
            SortOrder.Ascending => "accessibility.sortedAscending",
            SortOrder.Descending => "accessibility.sortedDescending",
            _ => "accessibility.notSorted",
        } : "accessibility.notSorted";
        return $"{name}, {grid.Language[sortKey]}";
    }

    private sealed class TextCell : DataGridViewTextBoxCell
    {
        public TextCell() { }

        protected override AccessibleObject CreateAccessibilityInstance() =>
            new TextAccessibility(this);

        private sealed class TextAccessibility(DataGridViewCell owner)
            : DataGridViewTextBoxCellAccessibleObject(owner)
        {
            public override string? Name
            {
                get => CellName(Owner);
                set { }
            }
        }
    }

    private sealed class LinkCell : DataGridViewLinkCell
    {
        public LinkCell() { }

        protected override AccessibleObject CreateAccessibilityInstance() =>
            new LinkAccessibility(this);

        private sealed class LinkAccessibility(DataGridViewCell owner)
            : DataGridViewLinkCellAccessibleObject(owner)
        {
            public override string? Name
            {
                get => CellName(Owner);
                set { }
            }
        }
    }
}
