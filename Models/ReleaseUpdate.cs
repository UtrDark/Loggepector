using System;

namespace Loggepector.Models;

public sealed record ReleaseUpdate(Uri? Url, string Description, Uri? Asset = null);
