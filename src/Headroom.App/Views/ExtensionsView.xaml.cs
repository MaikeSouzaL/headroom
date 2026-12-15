using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Headroom.App.Views;

public partial class ExtensionsView : UserControl
{
    private bool _fixPending;

    public ExtensionsView()
    {
        InitializeComponent();

        // A grade agrupada por perfil encolhe todas as colunas para a largura mínima na primeira medição e não
        // volta sozinha. Reaplicar as larguras depois do layout (e quando a lista muda) restaura as colunas.
        Grid.Loaded += (_, _) => ScheduleColumnFix();
        ((INotifyCollectionChanged)Grid.Items).CollectionChanged += (_, _) => ScheduleColumnFix();
    }

    private void ScheduleColumnFix()
    {
        if (_fixPending)
        {
            return;
        }

        _fixPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _fixPending = false;
            foreach (var column in Grid.Columns)
            {
                var width = column.Width;
                column.Width = new DataGridLength(0);
                column.Width = width;
            }
        });
    }
}
