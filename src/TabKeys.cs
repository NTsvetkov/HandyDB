namespace HandyDb;

/// <summary>Таб, в който се записва. Ctrl+S прави същото като бутона.</summary>
internal interface ISaves
{
    Task SaveAsync();
}

/// <summary>Таб с търсене или филтър за Ctrl+F.</summary>
internal interface ISearches
{
    void Find();
}
