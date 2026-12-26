FROM mcr.microsoft.com/dotnet/sdk@sha256:ddbaedfc8b774389d91a511af08b77296f2c7a8d15d86f6214d2a87166933625 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/Haby.Configuration.Contracts/ src/Haby.Configuration.Contracts/
COPY src/Haby.Configuration.Client/ src/Haby.Configuration.Client/
COPY examples/orders/ examples/orders/
WORKDIR /src/examples/orders
RUN dotnet restore Orders.csproj --configfile NuGet.Config --locked-mode \
    && dotnet publish Orders.csproj -c Release --no-restore -o /orders

FROM mcr.microsoft.com/dotnet/runtime@sha256:342e2476e856efde687241821612b1d6792a76192ca71a28e31147314821dbb0 AS service
WORKDIR /app
COPY --from=build /orders .
USER $APP_UID

FROM service AS v1
ENTRYPOINT ["dotnet", "Orders.dll", "v1"]

FROM service AS v2
ENTRYPOINT ["dotnet", "Orders.dll", "v2"]
