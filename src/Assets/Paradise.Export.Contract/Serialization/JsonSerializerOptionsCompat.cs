#if !NET11_0_OR_GREATER
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Paradise.Export.Serialization
{
    /// <summary>The net10.0 build's stand-in for .NET 11's <c>JsonSerializerOptions.GetTypeInfo&lt;T&gt;()</c>.</summary>
    internal static class JsonSerializerOptionsCompat
    {
        public static JsonTypeInfo<T> GetTypeInfo<T>(this JsonSerializerOptions options) =>
            (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
    }
}
#endif
