FROM mcr.microsoft.com/dotnet/sdk:9.0 AS test
WORKDIR /src

COPY Directory.Build.props .editorconfig ./
COPY src/CrossSpace.Core/CrossSpace.Core.csproj src/CrossSpace.Core/
COPY tests/CrossSpace.Tests/CrossSpace.Tests.csproj tests/CrossSpace.Tests/

RUN dotnet restore tests/CrossSpace.Tests/CrossSpace.Tests.csproj

COPY src/CrossSpace.Core/ src/CrossSpace.Core/
COPY tests/CrossSpace.Tests/ tests/CrossSpace.Tests/

RUN dotnet build tests/CrossSpace.Tests/CrossSpace.Tests.csproj -c Release --no-restore
RUN dotnet test tests/CrossSpace.Tests/CrossSpace.Tests.csproj -c Release --no-build --verbosity normal

ENTRYPOINT ["dotnet", "test", "tests/CrossSpace.Tests/CrossSpace.Tests.csproj", "-c", "Release", "--no-build", "--verbosity", "normal"]
