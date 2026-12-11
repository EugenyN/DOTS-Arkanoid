![Arkanoid logo](/Images/icon.png)

# DOTS Arkanoid

It's a clone of the classic arcade game, created with Unity DOTS technologies. The game is based on the original Arkanoid gameplay. The visual style refers to the games of the 16-bit era.

The goal of this project is to get to know Unity DOTS better. DOTS (Data-Oriented Technology Stack) is a set of technologies developed by Unity for building high-performance, multithreaded code. The most important part of DOTS is the ECS component system, which allows you to write code in a data-oriented way. The DOTS Arkanoid project uses physics and rendering built on ECS. Some technical details are described below.

<p align="center">
  <img src="Images/1.png" width="45%" alt="Screenshot 1">&nbsp;&nbsp;
  <img src="Images/2.png" width="45%" alt="Screenshot 2">
</p>
<p align="center">
  <img src="Images/3.png" width="45%" alt="Screenshot 3">&nbsp;&nbsp;
  <img src="Images/4.png" width="45%" alt="Screenshot 4">
</p>

## Game design details

* Original game mechanics and retro look inspired by the [Arkanoid](https://en.wikipedia.org/wiki/Arkanoid) arcade game and SNES Arkanoid: Doh It Again (1997) by Taito. Local co-op mode inspired by Block Block (World 910910), an arcade game by Capcom.
* For input you can use a touch screen, the keyboard (A, D, Left, Right, Space, Enter), a mouse (player 1 only) and gamepads (Xbox Controller/XInput).
* Catch, Enlarge, Laser, Disruption and other power-ups are implemented; hi-score and ball speed-up mechanics are implemented as well.
* 5 original stages are included, arcade version of field size 13x18 is used.
* The ball movement and bouncing physics are close to the original Arkanoid physics.
* Press Alt+Enter to switch between full-screen and windowed modes (for desktop builds).

## Tech details

* I tried to avoid excessive sync points in the simulation code. Burst compilation and job scheduling are used for most jobs.
* URP + [Entities Graphics](https://docs.unity3d.com/Packages/com.unity.entities.graphics@6.7/manual/index.html) with a shader for UV coordinate animation.
* [DOTS Physics](https://docs.unity3d.com/Packages/com.unity.physics@6.7/index.html) for triggers (ICollisionEventsJob), queries (CastCollider) and mask filtering
* You can use the "F1" cheat button to spawn multiple balls.
* To enable Benchmark mode, make BenchmarkLevelsSettings active and deactivate LevelsSettings in the scene. This mode simulates 1,000 or more balls and 20,000 blocks.
* Automated tests (Unity Test Framework): EditMode tests cover game systems, the frame pipeline and the event lifecycle via a reusable test world; PlayMode smoke tests run the real scene end to end with real physics.

## How to run

* Open the project in Unity, load `Assets/Scenes/Arkanoid.unity` and enter Play mode.
* To remove the "Display 1 no cameras rendering" message in Unity, uncheck "Warn if no cameras rendering" by right-clicking the three vertical dots (or the tab itself) in the top-right corner of the Game view.

## Links

* [Systems Interaction in Entity-Component-System (Events)](https://medium.com/@ben.rasooli/systems-interaction-in-entity-component-system-events-4a050153c8ac)
* [Unity DOTS forum](https://forum.unity.com/forums/data-oriented-technology-stack.147/)
* [Introduction to DOTS for advanced Unity developers](https://unity.com/resources/introduction-to-dots-ebook)
* [Arkanoid StrategyWiki](https://strategywiki.org/wiki/Arkanoid/Gameplay)

## Third party resources

* "Press Start 2P" font, designed by CodeMan38 (OFL)
* Title logo "Wonder Boy/Sega" by [Arcade Font Writer](https://arcade.photonstorm.com/)
* Sprites from Arkanoid: Doh it Again 1997 SNES/Taito
* Sound effects from Arkanoid II NES/Taito
* Original Arkanoid gameplay by Taito Corporation

## Download

You can download DOTS Arkanoid packages for Android and Windows on the [Releases page](../../releases).

## License

Copyright (c) 2022-2026 Eugeny Novikov. The source code is under the MIT license. See [LICENSE](LICENSE).

Third-party resources listed above are not covered by the MIT license and remain under their respective owners' licenses and copyrights.
