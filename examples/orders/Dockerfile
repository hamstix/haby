FROM mcr.microsoft.com/dotnet/sdk@sha256:18f02aea0d72255a99c7477c33cd4455edc1aa2bc610ac60278fe56d0880d9ca AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/Haby.Configuration.Contracts/ src/Haby.Configuration.Contracts/
COPY src/Haby.Configuration.Client/ src/Haby.Configuration.Client/
COPY examples/orders/ examples/orders/
WORKDIR /src/examples/orders
RUN dotnet restore Orders.csproj --configfile NuGet.Config --locked-mode \
    && dotnet publish Orders.csproj -c Release --no-restore -o /orders

FROM mcr.microsoft.com/dotnet/runtime@sha256:30c4b55c34a648083774dd3bd81459eebbf55e667e60b7e690035d5369f2f559 AS service
WORKDIR /app
COPY --from=build /orders .
USER $APP_UID

FROM service AS v1
ENTRYPOINT ["dotnet", "Orders.dll", "v1"]

FROM service AS v2
ENTRYPOINT ["dotnet", "Orders.dll", "v2"]
