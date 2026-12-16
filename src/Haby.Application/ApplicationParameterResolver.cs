using System.Collections.Immutable;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

public enum ApplicationParameterOrigin { ApplicationDefault, ComponentDefault, ApplicationAssignment, ComponentAssignment }

public sealed record ApplicationParameterLayer(ApplicationParameterOrigin Origin, ConfigurationValue? Value, bool IsCompatible);

public sealed record ResolvedApplicationParameter(ManifestLocalId Parameter, bool IsDeclared, IReadOnlyList<ApplicationParameterLayer> Layers)
{
    public ApplicationParameterLayer? Effective => Layers.LastOrDefault() is { IsCompatible: true } layer ? layer : null;
}

/// <summary>Resolves existing immutable declaration and assignment inputs without catalog or deployment access.</summary>
public static class ApplicationParameterResolver
{
    public static IReadOnlyList<ResolvedApplicationParameter> Resolve(NormalizedApplicationManifest manifest,
        EnvironmentId environment, ManifestLocalId? component, IReadOnlyDictionary<ManifestLocalId, ConfigurationValue> applicationAssignments,
        IReadOnlyDictionary<ManifestLocalId, ConfigurationValue> componentAssignments)
    {
        var declaration = manifest.Spec;
        var defaults = component is not null ? declaration.Components.GetValueOrDefault(component)?.ParameterDefaults : null;
        return declaration.Parameters.Keys.Concat(applicationAssignments.Keys).Concat(componentAssignments.Keys)
            .Distinct().OrderBy(key => key.Value, StringComparer.Ordinal)
            .Select(key => ResolveOne(key, declaration.Parameters.GetValueOrDefault(key), environment, manifest.ApplicationId,
                defaults?.GetValueOrDefault(key), applicationAssignments.GetValueOrDefault(key),
                componentAssignments.GetValueOrDefault(key), defaults is not null)).ToImmutableArray();
    }

    public static bool AcceptsLiteral(NormalizedParameterDefinition definition, ConfigurationValue value) => (definition, value) switch
    {
        (NormalizedStringParameter text, ConfigurationString literal) =>
            ParameterValueRules.AcceptsString(literal.Value, text.MinLength, text.MaxLength, text.AllowedValues),
        (NormalizedBooleanParameter, ConfigurationBoolean) => true,
        (NormalizedObjectParameter, ConfigurationObject literal) => IsOrdinary(literal),
        (NormalizedIntegerParameter integer, ConfigurationNumber literal) =>
            ParameterValueRules.AcceptsNumber(ExactManifestNumber.Parse(literal.CanonicalText), true,
                integer.Minimum, integer.Maximum, integer.AllowedValues),
        (NormalizedNumberParameter number, ConfigurationNumber literal) =>
            ParameterValueRules.AcceptsNumber(ExactManifestNumber.Parse(literal.CanonicalText), false,
                number.Minimum, number.Maximum, number.AllowedValues),
        _ => false
    };

    private static bool IsOrdinary(ConfigurationValue value) => value switch
    {
        ConfigurationObject item => item.Members.Values.All(IsOrdinary),
        ConfigurationArray item => item.Items.All(IsOrdinary),
        ConfigurationNull or ConfigurationBoolean or ConfigurationNumber or ConfigurationString => true,
        _ => false
    };

    private static ResolvedApplicationParameter ResolveOne(ManifestLocalId key, NormalizedParameterDefinition? declaration,
        EnvironmentId environment, ApplicationId application, ConfigurationValue? componentDefault,
        ConfigurationValue? applicationAssignment, ConfigurationValue? componentAssignment, bool componentExists)
    {
        var layers = ImmutableArray.CreateBuilder<ApplicationParameterLayer>(4);
        void Add(ApplicationParameterOrigin origin, ConfigurationValue? value, bool scopeExists = true) =>
            layers.Add(new(origin, value, scopeExists && declaration is not null && value is not null && AcceptsLiteral(declaration, value)));

        if (declaration?.Default is { } initial)
            Add(ApplicationParameterOrigin.ApplicationDefault, Literal(initial, environment, application));
        if (componentDefault is not null) Add(ApplicationParameterOrigin.ComponentDefault, componentDefault);
        if (applicationAssignment is not null) Add(ApplicationParameterOrigin.ApplicationAssignment, applicationAssignment);
        if (componentAssignment is not null) Add(ApplicationParameterOrigin.ComponentAssignment, componentAssignment, componentExists);
        return new(key, declaration is not null, layers.ToImmutable());
    }

    private static ConfigurationValue? Literal(NormalizedParameterDefault value, EnvironmentId environment, ApplicationId application) =>
        value switch
        {
            NormalizedLiteralDefault { Value: NormalizedStringScalar text } => new ConfigurationString(text.Value),
            NormalizedLiteralDefault { Value: NormalizedBooleanScalar boolean } => new ConfigurationBoolean(boolean.Value),
            NormalizedLiteralDefault { Value: NormalizedIntegerScalar integer } => ConfigurationNumber.Parse(integer.Value.CanonicalText),
            NormalizedLiteralDefault { Value: NormalizedNumberScalar number } => ConfigurationNumber.Parse(number.Value.CanonicalText),
            NormalizedObjectDefault literal => literal.Value,
            NormalizedExpressionDefault expression when ParameterValueRules.Evaluate(expression.Source, environment, application) is { } rendered =>
                new ConfigurationString(rendered),
            _ => null
        };
}
