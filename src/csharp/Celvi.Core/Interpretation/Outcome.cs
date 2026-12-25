using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Diagnostics;

namespace Celvi.Core.Interpretation;

internal readonly record struct Outcome(Constant? Value, Diagnostic? Error = null, StaticFault? Fault = null);