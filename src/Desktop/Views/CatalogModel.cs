using CommunityToolkit.Mvvm.ComponentModel;

namespace Hub;

public partial class CatalogModel : ObservableObject
{
    [ObservableProperty] private object[] items = [];
}
