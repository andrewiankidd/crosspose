using Crosspose.Core.Configuration;

namespace Crosspose.Core.Tests.Configuration;

public class DekomposeTargetOsValueTypesTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"dekompose-{Guid.NewGuid():N}.yml");

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public void TargetOsValues_KeepBooleansAndNumbersTypedAndQuotedNumbersAsStrings()
    {
        File.WriteAllText(_path, """
            dekompose:
              custom-rules:
              - match: '*platform'
                target-os:
                  windows:
                    values:
                      reports:
                        enabled: false
                        port: 8080
                        tag: '1667823'
            """);

        var rule = Assert.Single(CrossposeConfigurationStore.LoadDekomposeConfiguration(_path).CustomRules!);
        var reports = (IDictionary<object, object>)rule.TargetOs["windows"].Values["reports"]!;

        Assert.Equal(false, reports["enabled"]);
        Assert.Equal(8080L, Convert.ToInt64(reports["port"]));
        Assert.Equal("1667823", reports["tag"]);
    }
}
