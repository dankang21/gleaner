# Third-party notices

Gleaner's own code is under the MIT License (see [LICENSE](LICENSE)). It also contains the code below, adapted from
another project and covered by that project's license.

## zlib

`Crc32.Combine` in `src/Gleaner.Core/Decoding/Crc32.cs` and `CrcCombiner` in `src/Gleaner.Core/Download/DownloadSupport.cs`
are C# adaptations of `crc32_combine()` from zlib 1.2.11 (`crc32.c`, Copyright (C) 1995-2006, 2010, 2011, 2012, 2016
Mark Adler). They are altered versions and are not the original software. zlib is distributed under this notice:

```text
  Copyright (C) 1995-2017 Jean-loup Gailly and Mark Adler

  This software is provided 'as-is', without any express or implied
  warranty.  In no event will the authors be held liable for any damages
  arising from the use of this software.

  Permission is granted to anyone to use this software for any purpose,
  including commercial applications, and to alter it and redistribute it
  freely, subject to the following restrictions:

  1. The origin of this software must not be misrepresented; you must not
     claim that you wrote the original software. If you use this software
     in a product, an acknowledgment in the product documentation would be
     appreciated but is not required.
  2. Altered source versions must be plainly marked as such, and must not be
     misrepresented as being the original software.
  3. This notice may not be removed or altered from any source distribution.

  Jean-loup Gailly        Mark Adler
  jloup@gzip.org          madler@alumni.caltech.edu
```

## Test-only packages

The tests use xUnit and xunit.runner.visualstudio (Apache-2.0) and Microsoft.NET.Test.Sdk (MIT), restored from NuGet
when the tests are built. They are not part of Gleaner's own program files.
