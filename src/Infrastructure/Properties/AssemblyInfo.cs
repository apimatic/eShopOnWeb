using System.Runtime.CompilerServices;

// The Maxio subscription service exposes small pure helpers (reference building, name
// derivation) as internal so they can be unit tested without widening the public surface.
[assembly: InternalsVisibleTo("UnitTests")]