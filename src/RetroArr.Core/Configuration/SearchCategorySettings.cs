using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace RetroArr.Core.Configuration
{
    // Newznab category filter of the manual release search.
    // "default" = per-platform defaults, "custom" = Categories for every platform, "off" = no filter.
    [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
    [SuppressMessage("Microsoft.Design", "CA1002:DoNotExposeGenericLists")]
    public class SearchCategorySettings
    {
        public string Mode { get; set; } = "default";
        public List<int> Categories { get; set; } = new();
    }
}
