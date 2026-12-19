{
  description = "Adamantine: Surgical Rust FFI accelerator for tModLoader (.NET 8)";

  inputs = {
    nixpkgs.url = "nixpkgs";
  };

  outputs = { self, nixpkgs }:
    let
      system = "x86_64-linux";
      pkgs = import nixpkgs { inherit system; };
    in
    {
      devShells.${system}.default = pkgs.mkShell {
        packages = with pkgs; [
          # Rust toolchain
          rustc
          cargo
          clippy
          rustfmt

          # .NET 8 SDK for building tModLoader mods & profiling
          dotnet-sdk_8

          # Inspection & profiling utilities
          git
          jq
        ];

        shellHook = ''
          export DOTNET_CLI_TELEMETRY_OPTOUT=1
          export DOTNET_NOLOGO=1
          echo "Adamantine devShell ready (rustc $(rustc --version | cut -d' ' -f2), dotnet $(dotnet --version))"
        '';
      };
    };
}
