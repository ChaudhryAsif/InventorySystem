using System.ComponentModel.DataAnnotations;
using InventorySystem.Core.Models;

namespace InventorySystem.Tests;

// These columns receive the item name, so they must hold a long one.
public class ItemNameLengthTests
{
    [Theory]
    [InlineData(typeof(SaleInvoiceBody), "Descr")]
    [InlineData(typeof(SaleReturnBody), "Descr")]
    [InlineData(typeof(PurchaseInvoiceBody), "Descr")]
    [InlineData(typeof(PurchaseReturnBody), "Descr")]
    [InlineData(typeof(ProductionMaterial), "ItemName")]
    [InlineData(typeof(ProductionConsumption), "ItemName")]
    public void ItemNameColumns_Hold300Characters(Type model, string property)
    {
        var limit = model.GetProperty(property)!.GetCustomAttributes(typeof(StringLengthAttribute), false)
            .Cast<StringLengthAttribute>().Single();

        Assert.Equal(300, limit.MaximumLength);
    }
}
