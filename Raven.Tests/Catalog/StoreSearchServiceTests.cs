using System.Reflection;
using System.Runtime.CompilerServices;

namespace Raven.Tests.Catalog;

public sealed class StoreSearchServiceTests
{
    [Theory]
    [InlineData("C#", "C%23")]
    [InlineData("C++", "C%2B%2B")]
    [InlineData("AT&T", "AT%26T")]
    [InlineData("two words", "two%20words")]
    [InlineData("%23", "%2523")]
    public void QueryText_IsEscapedAsOneUriComponent(string query, string expected) =>
        Assert.Equal(expected, StoreSearchService.EscapeQuery(query));

    [Theory]
    [InlineData(nameof(StoreSearchService.SearchAsync))]
    [InlineData(nameof(StoreSearchService.GetSuggestionsAsync))]
    public void BothQueries_CallTheEscapingHelperWithoutNetwork(string methodName)
    {
        var type = typeof(StoreSearchService);
        var helper = type.GetMethod("EscapeQuery", BindingFlags.Static | BindingFlags.NonPublic)!;
        var stateMachine = type.GetMethod(methodName)!.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        var body = stateMachine.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance)!.GetMethodBody()!.GetILAsByteArray()!;
        // Verify the call in compiled wiring without invoking either static network API.
        byte[] call = [0x28, .. BitConverter.GetBytes(helper.MetadataToken)];
        Assert.True(body.AsSpan().IndexOf(call) >= 0);
    }
}
