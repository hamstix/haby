using Haby.Application;

namespace Haby.PostgreSql;

internal static class PostgreSqlPairExecution
{
    internal static bool IsSupported(AcceptedOperation accepted, PreparedProviderConfiguration configuration)
    {
        try
        {
            var omitAccess = accepted.Nodes.Count == 4 && accepted.IsInitial;
            var expected = new List<DurableOperationNode>();
            foreach (var member in accepted.Inputs.Members)
            {
                var inputs = accepted.Inputs.ForMember(member.Key);
                var admission = new PostgreSqlPairResourceAdmission(member.Value.Declaration.Type);
                if (!admission.Validate(inputs, configuration)) return false;
                expected.AddRange(admission.Plan(inputs, configuration).Where(node =>
                    !omitAccess || node.Action != PostgreSqlApplicationAccessAction.RegistrationKey));
            }
            return new DurableOperationGraph(expected).Equals(new DurableOperationGraph(accepted.Nodes));
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }
}
