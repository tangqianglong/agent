using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("CodingAgent.UnitTests")]

// The trusted infrastructure implementation consumes the session-owned internal authority.
[assembly: InternalsVisibleTo("CodingAgent.Infrastructure")]
