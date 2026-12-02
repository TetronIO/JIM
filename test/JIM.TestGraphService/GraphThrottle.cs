// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.TestGraphService;

/// <summary>
/// What the harness's <c>/_stand-in/throttle</c> control asks for (#1468): refuse the next <see cref="Requests"/> Graph
/// requests with HTTP 429, each asking JIM to wait <see cref="RetryAfterSeconds"/>. Zero requests stops throttling.
/// </summary>
public sealed record GraphThrottle(int Requests, int RetryAfterSeconds);
