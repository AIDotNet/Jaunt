using Jaunt;

namespace Jaunt.Benchmarks.Deep;

public sealed class PluginItem
{
    public string Sku { get; set; } = "";
    public int Qty { get; set; }
    public double Price { get; set; }
}

public sealed class PluginInput
{
    public string Id { get; set; } = "";
    public List<PluginItem> Items { get; set; } = new();
}

public sealed class PluginOutput
{
    public string Id { get; set; } = "";
    public int Count { get; set; }
    public double Total { get; set; }
}

public sealed class FlatDto
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public double Price { get; set; }
}

public sealed class NestedDto
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public List<NestedItem> Items { get; set; } = new();
}

public sealed class NestedItem
{
    public string Sku { get; set; } = "";
    public int Qty { get; set; }
}

/// <summary>Hand-written DTO descriptors shared by the host-boundary and concurrency dimensions.</summary>
public static class DeepDtos
{
    public static readonly JsTypeInfo<PluginItem> PluginItemInfo =
        JsTypeInfo.Object<PluginItem>()
            .Property("sku", x => x.Sku, JsTypeInfo.String!)
            .Property("qty", x => x.Qty, JsTypeInfo.Int32)
            .Property("price", x => x.Price, JsTypeInfo.Double)
            .Factory(r => new PluginItem
            {
                Sku = r.Required("sku", JsTypeInfo.String) ?? "",
                Qty = r.Required("qty", JsTypeInfo.Int32),
                Price = r.Required("price", JsTypeInfo.Double),
            })
            .Build();

    public static readonly JsTypeInfo<List<PluginItem>> PluginItemListInfo = JsTypeInfo.List(PluginItemInfo);

    public static readonly JsTypeInfo<PluginInput> PluginInputInfo =
        JsTypeInfo.Object<PluginInput>()
            .Property("id", x => x.Id, JsTypeInfo.String!)
            .Property("items", x => x.Items, PluginItemListInfo)
            .Factory(r => new PluginInput
            {
                Id = r.Required("id", JsTypeInfo.String) ?? "",
                Items = r.Required("items", PluginItemListInfo) ?? new List<PluginItem>(),
            })
            .Build();

    public static readonly JsTypeInfo<PluginOutput> PluginOutputInfo =
        JsTypeInfo.Object<PluginOutput>()
            .Property("id", x => x.Id, JsTypeInfo.String!)
            .Property("count", x => x.Count, JsTypeInfo.Int32)
            .Property("total", x => x.Total, JsTypeInfo.Double)
            .Factory(r => new PluginOutput
            {
                Id = r.Required("id", JsTypeInfo.String) ?? "",
                Count = r.Required("count", JsTypeInfo.Int32),
                Total = r.Required("total", JsTypeInfo.Double),
            })
            .Build();

    public static readonly JsTypeInfo<FlatDto> FlatDtoInfo =
        JsTypeInfo.Object<FlatDto>()
            .Property("name", x => x.Name, JsTypeInfo.String!)
            .Property("count", x => x.Count, JsTypeInfo.Int32)
            .Property("price", x => x.Price, JsTypeInfo.Double)
            .Factory(r => new FlatDto
            {
                Name = r.Required("name", JsTypeInfo.String) ?? "",
                Count = r.Required("count", JsTypeInfo.Int32),
                Price = r.Required("price", JsTypeInfo.Double),
            })
            .Build();

    public static readonly JsTypeInfo<NestedItem> NestedItemInfo =
        JsTypeInfo.Object<NestedItem>()
            .Property("sku", x => x.Sku, JsTypeInfo.String!)
            .Property("qty", x => x.Qty, JsTypeInfo.Int32)
            .Factory(r => new NestedItem
            {
                Sku = r.Required("sku", JsTypeInfo.String) ?? "",
                Qty = r.Required("qty", JsTypeInfo.Int32),
            })
            .Build();

    public static readonly JsTypeInfo<NestedDto> NestedDtoInfo =
        JsTypeInfo.Object<NestedDto>()
            .Property("name", x => x.Name, JsTypeInfo.String!)
            .Property("count", x => x.Count, JsTypeInfo.Int32)
            .Property("items", x => x.Items, JsTypeInfo.List(NestedItemInfo))
            .Factory(r => new NestedDto
            {
                Name = r.Required("name", JsTypeInfo.String) ?? "",
                Count = r.Required("count", JsTypeInfo.Int32),
                Items = r.Required("items", JsTypeInfo.List(NestedItemInfo)) ?? new List<NestedItem>(),
            })
            .Build();

    public static PluginInput CreatePluginInput() => new()
    {
        Id = "order-1",
        Items =
        {
            new PluginItem { Sku = "a", Qty = 1, Price = 2.5 },
            new PluginItem { Sku = "b", Qty = 0, Price = 1.0 },
            new PluginItem { Sku = "c", Qty = 3, Price = 4.0 },
        },
    };

    public static FlatDto CreateFlatDto() => new() { Name = "sample", Count = 42, Price = 12.5 };

    public static NestedDto CreateNestedDto() => new()
    {
        Name = "nested",
        Count = 32,
        Items = Enumerable.Range(0, 32).Select(i => new NestedItem { Sku = "sku-" + i, Qty = i }).ToList(),
    };
}
