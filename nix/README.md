# How to update

1. Setup `nix`

2. Change the version in `nix/package.nix` (`sanabi_release.py` already does this). The source is this checkout, so there is no hash to update

3. In the root of the project call the `nix run .#fetch-deps nix/deps.json`

4. Test it out with `nix build .`

5. Profit

6. ???
