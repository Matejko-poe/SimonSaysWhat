# Simon Says What
Maven helper for Tiktok brain

## What It Does

During the Maven boss fight, Maven periodically runs a memory game where three floor tiles light up in sequence. The player must memorize the sequence and then repeat it by running to each tile in order. 

This plugin:
- Records the sequence as Maven shows it
- Highlights the first tile green so the player knows where to stand before the repeating phase begins
- Advances through the sequence as the player steps on each tile
- Shows the upcoming tile in yellow so the player can plan movement
- Draws sector wedges in the game world, on the minimap, or both

Special thanks to the ExileAPI team and https://github.com/ParogDev/ for his tooling.