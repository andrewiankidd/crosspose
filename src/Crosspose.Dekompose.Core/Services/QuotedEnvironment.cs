using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Crosspose.Dekompose.Core.Services;

/// <summary>
/// Compose environment values written as double-quoted YAML strings, so a YAML 1.1 loader such as
/// podman-compose keeps them as text: an unquoted on, yes or 0123 would come back as True or 83.
/// </summary>
public static class QuotedEnvironment
{
    public static Dictionary<string, QuotedValue> From(IReadOnlyDictionary<string, string> environment) =>
        environment.ToDictionary(kvp => kvp.Key, kvp => new QuotedValue(kvp.Value ?? string.Empty));

    public sealed class QuotedValue : IYamlConvertible
    {
        public QuotedValue(string value) => Value = value;

        public string Value { get; private set; }

        public void Read(IParser parser, Type expectedType, ObjectDeserializer nestedObjectDeserializer) =>
            Value = parser.Consume<Scalar>().Value;

        public void Write(IEmitter emitter, ObjectSerializer nestedObjectSerializer) =>
            emitter.Emit(new Scalar(null, null, Value, ScalarStyle.DoubleQuoted, true, true));

        public override string ToString() => Value;
    }
}
