using Crosspose.Core.Orchestration;

namespace Crosspose.Core.Tests.Orchestration;

public class ImageNamesTests
{
    [Theory]
    [InlineData("registry.example.io/team/mychart-web:9.24.5-main", "mychart-web:9.24.5-main")]
    [InlineData("localhost:5000/app:1", "app:1")]
    [InlineData("mcr.microsoft.com/mssql/server:2022-latest", "server:2022-latest")]
    [InlineData("nginx", "nginx")]
    [InlineData("nginx:1.27", "nginx:1.27")]
    [InlineData("registry.example.io/app@sha256:0123456789abcdef0123", "app@0123456789ab")]
    [InlineData("registry.example.io/app:1@sha256:0123456789abcdef0123", "app:1@0123456789ab")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void Short_KeepsNameAndTagOnly(string? image, string expected) => Assert.Equal(expected, ImageNames.Short(image));
}
