using PvfLib;

namespace DfoServer.GameWorld.Items;

// 本版扩展券只提高一个背包档位；商店兑换材料不属于使用成本。
internal sealed record InventoryExpansionDefinition(ItemTemplate Item)
{
    public static InventoryExpansionDefinition? Parse(RecoveryConsumableFile file, ItemTemplate item)
    {
        var raw = file.Stackable;
        // 早期活动与商城券（8251、2660296..2660298、2683675、490008393 等）漏写 [action type]，
        // 但匹配客户端仍按“物品栏扩展券”把双击路由到 CMD430；只随名称兼容这一族，其他动作声明不放宽。
        bool declaredAction = StackableActionCatalog.Arguments(raw) is { Label: "[upgrade inventory]", Parameters.Count: 0 };
        bool namedLegacyCoupon = !raw.HasActionType && IsInventoryExpansionCouponName(item.Name);
        if (!declaredAction && !namedLegacyCoupon)
            return null;
        if (raw.TemplateId != item.Id || file.TemplateId != item.Id || item.Kind != ItemKind.Consumable || item.UseForbidden ||
            file.StructureDiagnostics.Length != 0 || raw.TypeDeclaration is not { Label: "[etc]", Parameters: [0] } ||
            raw.HasUseActionPacket && raw.DeclaredUseActionPacket != 0 ||
            raw.HasMinimumLevel && raw.DeclaredMinimumLevel is null || raw.HasMaximumLevel && raw.DeclaredMaximumLevel is null ||
            raw.HasUsableJobs && raw.DeclaredUsableJobs is not { Count: > 0 } ||
            file.DeclaredFields.Any(field => !ItemUseFields.IsSharedTag(field) && field is not ("name" or "explain" or "flavor text" or "grade" or "rarity" or
                "usable job" or "attach type" or "minimum level" or "maximum level" or "icon" or "icon mark" or
                "stackable type" or "move wav" or "expiration date" or "action type" or "stack limit" or
                "action usable place" or "usable period" or "impossible contents" or "item category" or
                "need material" or "purchase limit" or "use action packet" or "daily purchase limit")))
            return null;
        return new(item);
    }

    // 资源缺失动作声明的券仍保留原名；礼盒/礼包是开启容器，不能当作直接扩容券。
    static bool IsInventoryExpansionCouponName(string name) =>
        (name.Contains("物品栏扩展券", StringComparison.Ordinal) || name.Contains("背包扩展券", StringComparison.Ordinal)) &&
        !name.Contains("礼盒", StringComparison.Ordinal) && !name.Contains("礼包", StringComparison.Ordinal) &&
        !name.Contains("箱", StringComparison.Ordinal);
}
